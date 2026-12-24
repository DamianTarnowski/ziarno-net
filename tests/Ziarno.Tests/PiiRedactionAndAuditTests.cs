using Microsoft.Extensions.AI;
using Ziarno.Polish;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Luhn and payment card validation in <see cref="PolishIds"/>, the 14-digit REGON check, multi-category PII redaction with checksum
/// verification, and a personal data (GDPR) audit without leaks in <see cref="PiiMasker"/> and <see cref="Toolbox.PersonalDataMaskOptions"/>.
/// </summary>
[Collection(nameof(TimingSensitiveCollection))]
public sealed class PiiRedactionAndAuditTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("4532-0151-1283-0366", true, true)]    // Visa, 16 digits
    [InlineData("4532 0151 1283 0366", true, true)]    // spaces
    [InlineData("4532015112830366", true, true)]       // 16 contiguous digits
    [InlineData("3782 822463 10005", true, true)]      // Amex, 15 digits (4-6-5)
    [InlineData("3612 345678 9013", true, true)]       // Diners, 14 digits (4-6-4)
    [InlineData("6221 2600 1234 5678 904", true, true)] // 19-digit card (4-4-4-4-3)
    [InlineData("1764329223002", true, false)]         // Unix timestamp in ms: Luhn OK, but prefix 1 is not a card IIN
    [InlineData("12345678500120", true, false)]        // 14-digit REGON: Luhn OK, but prefix 1 is not a card IIN
    [InlineData("79927398713", true, false)]           // short Luhn number (11 digits): Luhn OK, too short for a card
    [InlineData("4532-0151-1283-0367", false, false)]  // wrong check digit
    [InlineData("0000 0000 0000 0000", false, false)]  // all zeros are rejected
    [InlineData("4532-0151-ABCD-0366", false, false)]  // letters
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void PolishIds_IsValidLuhn_and_IsValidPaymentCard_distinguish_cards_from_ordinary_Luhn_numbers(
        string? input, bool expectedLuhn, bool expectedCard)
    {
        Assert.Equal(expectedLuhn, PolishIds.IsValidLuhn(input));
        Assert.Equal(expectedCard, PolishIds.IsValidPaymentCard(input));
    }

    [Fact]
    public void PolishIds_IsValidRegon_rejects_a_zero_parent_unit_in_a_14_digit_REGON()
    {
        Assert.False(PolishIds.IsValidRegon("00000000000018"));
        Assert.True(PolishIds.IsValidRegon("12345678500120"));
        Assert.True(PolishIds.IsValidRegon("123456785"));
    }

    [Fact]
    public void PiiMasker_StrictPrivacy_redacts_all_8_categories_with_checksums_and_is_idempotent()
    {
        const string validEmail = "jan.kowalski+fv@sub.firma-test.pl";
        const string polishEmail = "żaneta.łódź@firma.xn--p1ai";
        const string validIbanPl = "PL61 1090 1014 0000 0712 1981 2874";
        const string validIbanSpacedPl = "PL 61 1090 1014 0000 0712 1981 2874";
        const string validNrb = "61 1090 1014 0000 0712 1981 2874";
        const string validCard = "4532-0151-1283-0366";
        const string validPesel = "44051401458";
        const string validPeselHyphen = "440514-01458";
        const string validNip = "PL 123-456-32-18";
        const string validRegon9 = "123456785";
        const string validRegon14 = "12345678500120";
        const string validPhoneIntl = "+48 (22) 123-45-67";
        const string validPhoneParens = "(+48 601 234 567)";
        const string validPhone00 = "0048 601 234 567";
        const string validPhoneLandline = "(022) 123-45-67";
        const string validPhoneMobile = "601\u202F234\u202F567";
        const string validJwt = "eyJhbGciOiJIUzI1NiJ9.dGVzdHBheWxvYWQ.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U==";
        const string validToken = "sk_" + "live_Abc123def456ghi789jkl012mno345pqr678";   // made up; in two parts, so that secret scanners do not report it

        var text = $"""
            Kontakt: {validEmail}. Oraz {polishEmail}.
            Telefony: {validPhoneIntl}, {validPhoneParens}, {validPhone00}, {validPhoneLandline} lub {validPhoneMobile}.
            Rachunki: {validIbanPl} oraz {validIbanSpacedPl} oraz {validNrb}.
            Karta: {validCard}, PESEL: {validPesel} i {validPeselHyphen}, NIP: {validNip}, REGON: {validRegon9} i {validRegon14}.
            Sekrety: {validJwt} i {validToken}.
            """;

        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.True(result.HasMatches);
        Assert.Equal(18, result.TotalMatches);
        Assert.Equal(2, result.CountOf(PiiKind.Email));
        Assert.Equal(3, result.CountOf(PiiKind.Account));
        Assert.Equal(2, result.CountOf(PiiKind.Token));
        Assert.Equal(1, result.CountOf(PiiKind.PaymentCard));
        Assert.Equal(2, result.CountOf(PiiKind.Pesel));
        Assert.Equal(1, result.CountOf(PiiKind.Nip));
        Assert.Equal(2, result.CountOf(PiiKind.Regon));
        Assert.Equal(5, result.CountOf(PiiKind.Phone));
        // The period that ends the sentence after an email address and the parentheses around (+48 ...) are kept, and no "==" tail remains after a JWT.
        Assert.Contains("Kontakt: [email]. Oraz [email].", result.RedactedText, StringComparison.Ordinal);
        Assert.Contains("([phone])", result.RedactedText, StringComparison.Ordinal);
        Assert.DoesNotContain("[token]==", result.RedactedText, StringComparison.Ordinal);

        // None of the raw values remains in the redacted text.
        foreach (var secret in new[] { validEmail, polishEmail, validIbanPl, validNrb, validCard, validPesel, validPeselHyphen, "123-456-32-18", validRegon9, validRegon14, "601", "123-45-67", validJwt, validToken })
        {
            Assert.DoesNotContain(secret, result.RedactedText, StringComparison.Ordinal);
        }

        // Idempotence and value equality of the PiiRedactionResult / PiiAuditReport records.
        var secondPass = PiiMasker.Mask(result.RedactedText, PiiMaskOptions.StrictPrivacy);
        Assert.False(secondPass.HasMatches);
        Assert.Equal(result.RedactedText, secondPass.RedactedText);
        Assert.Equal(PiiMasker.Audit(text), PiiMasker.Audit(text));
        Assert.Equal(result, PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy));

        // Singular and plural in Describe(), and no raw PII.
        Assert.Equal("No sensitive data detected.", PiiMasker.Audit(result.RedactedText).Describe());
        Assert.Equal("Detected 1 occurrence of sensitive data: Pesel=1.", PiiMasker.Audit(validPesel).Describe());
        Assert.Equal("Detected 2 occurrences of sensitive data: Pesel=2.", PiiMasker.Audit($"{validPesel} {validPesel}").Describe());
        var rawDescription = PiiMasker.Audit(text).Describe();
        Assert.StartsWith("Detected 18 occurrences of sensitive data:", rawDescription, StringComparison.Ordinal);
        Assert.DoesNotContain(validEmail, rawDescription, StringComparison.Ordinal);
        Assert.DoesNotContain(validPesel, rawDescription, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("+1500 2026-12-24 przelew")]
    [InlineData("+1500.00 24.12.2026")]
    [InlineData("+12500 24.12.2026")]
    [InlineData("+1 500.00 24.12.2026")]
    [InlineData("+1 500 2026-12-24")]
    [InlineData("+1500.00 2300.00")]
    [InlineData("+1500.00 -200.00 24.12.2026")]
    [InlineData("+48 601.23 24.12.2026")]
    [InlineData("+48 601.23 2300.00")]
    public void Amount_with_a_sign_before_a_date_or_another_amount_is_not_a_phone(string text) =>
        Assert.Equal(text, PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy).RedactedText);

    [Theory]
    [InlineData("+48 601 234 567 24.12.2026", "[phone] 24.12.2026")]
    [InlineData("+48601 234 567 2026-12-24", "[phone] 2026-12-24")]
    [InlineData("+48 22 621 00 00 2026-12-24", "[phone] 2026-12-24")]
    [InlineData("+33612.34.56.78", "[phone]")]
    [InlineData("+4989 1234 5678", "[phone]")]
    [InlineData("+298 123 456 1500.00", null)]
    [InlineData("tel. +48 601.23 45.67", "tel. [phone]")]
    [InlineData("+48601.23 45.67", "[phone]")]
    [InlineData("tel. +420 601.23 45.67", "tel. [phone]")]
    [InlineData("+1500 2026-12-24, tel. +48 601 234 567", "+1500 2026-12-24, tel. [phone]")]
    public void Phone_before_a_date_or_an_amount_is_still_masked(string text, string? expected)
    {
        var masked = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy).RedactedText;

        if (expected is null) Assert.StartsWith("[phone]", masked, StringComparison.Ordinal);
        else Assert.Equal(expected, masked);
    }

    [Fact]
    public void IBAN_scanner_E164_order_cards_and_protection_of_URLs_and_amounts_give_no_false_alarms_or_leaks()
    {
        // Adjacent foreign IBANs, an IBAN after an underscore, a 15-character NO and a 32-character LC, and words after an IBAN ("PLN", "oraz").
        const string multiIban =
            "AT61 1904 3002 3457 3201 DE89 3704 0044 0532 0130 00 NO93 8601 1117 947 PLN konto_PL61109010140000071219812874";
        var ibanRes = PiiMasker.Mask(multiIban, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(4, ibanRes.CountOf(PiiKind.Account));
        Assert.Equal("[account] [account] [account] PLN konto_[account]", ibanRes.RedactedText);

        // A foreign E.164 number is not split by PESEL / NIP / REGON / card detection.
        const string e164Cases = "tel +48501234560, biuro +48 601234566, usa +1 1234563218, de +4917012345672";
        var e164Res = PiiMasker.Mask(e164Cases, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(4, e164Res.CountOf(PiiKind.Phone));
        Assert.Equal(0, e164Res.CountOf(PiiKind.Pesel));
        Assert.Equal(0, e164Res.CountOf(PiiKind.Nip));
        Assert.Equal(0, e164Res.CountOf(PiiKind.Regon));
        Assert.Equal(0, e164Res.CountOf(PiiKind.PaymentCard));
        Assert.Equal("tel [phone], biuro [phone], usa [phone], de [phone]", e164Res.RedactedText);

        // 19-digit cards (4-4-4-4-3) and Diners (4-6-4) are detected as a whole.
        var extraCards = PiiMasker.Mask("Card 6221 2600 1234 5678 904 oraz 3612 345678 9013.", PiiMaskOptions.PersonalData);
        Assert.Equal(2, extraCards.CountOf(PiiKind.PaymentCard));
        Assert.Equal("Card [card] oraz [card].", extraCards.RedactedText);

        // Ordinary numbers, amounts of money, URLs, Unix paths, key=value, timestamps, EAN-13 and invalid IBANs/NRBs/cards stay untouched.
        const string cleanBusinessText =
            "Zamówienie 99999999999 z dnia 2026-11-28 na kwotę 100 000 000 zł, 100 500 000 zł, 120 350 000,00 zł, " +
            "1 123 456 789 zł, 123 456 789 000 zł (faktura FV/2026/11/001, ts 1764329223002, EAN 1234567890128, " +
            "błędny IBAN PL00 1090 1014 0000 0712 1981 2874, PL00-1090-1014-0000-0712-1981-2874, " +
            "błędna karta 4532-0151-1283-0367, GUID 550e8400-e29b-41d4-a716-446655440000, " +
            "https://ksef.mf.gov.pl/api/online/Session/Status/20261128-SE-1234567890-ABCDEF1234-56, " +
            "/mnt/data/builds/sample-20261128/artifacts/pii-redaction, param=some-very-long-normal-value-1).";

        var strictClean = PiiMasker.Mask(cleanBusinessText, PiiMaskOptions.StrictPrivacy);
        Assert.False(strictClean.HasMatches, $"Unexpected matches: {strictClean.RedactedText}");
        Assert.Equal(cleanBusinessText, strictClean.RedactedText);

        // The PersonalData preset leaves a valid NIP and 9- and 14-digit REGON numbers (even a 14-digit one that passes Luhn).
        const string invoiceText = "Nabywca NIP 123-456-32-18, REGON 123456785 / 12345678500120, kontakt jan@example.com, PESEL 44051401458.";
        var personalResult = PiiMasker.Mask(invoiceText, PiiMaskOptions.PersonalData);
        Assert.Equal(2, personalResult.TotalMatches);
        Assert.Contains("123-456-32-18", personalResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains("12345678500120", personalResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains("[email]", personalResult.RedactedText, StringComparison.Ordinal);
        Assert.Contains("[PESEL]", personalResult.RedactedText, StringComparison.Ordinal);

        // With ValidateChecksums = false, the EU VAT number PL + 10 digits and the unknown country code AB12 are rejected, and a long email address with Email=false does not become a token.
        var noChecksumAccount = new PiiMaskOptions { Accounts = true, Pesel = false, Tokens = true, Email = false, ValidateChecksums = false };
        var vatAndEmail = PiiMasker.Mask("VAT-UE PL1234563218, AB12 3456 7890 1234, very_long_email_address_1234567890_user@company.example.com", noChecksumAccount);
        Assert.False(vatAndEmail.HasMatches);

        // All flags false -> fast path without changes.
        var noneEnabled = new PiiMaskOptions { Accounts = false, Pesel = false, Tokens = false };
        Assert.Equal("44051401458", PiiMasker.Mask("44051401458", noneEnabled).RedactedText);

        // Backward compatibility of the older PiiMasker.Mask(string?) and null validation.
        Assert.Equal("NIP 1234563218, nr [PESEL]", PiiMasker.Mask("NIP 1234563218, nr 99999999999"));
        Assert.Throws<ArgumentNullException>(() => PiiMasker.Mask("abc", null!));
        Assert.Equal("", PiiMasker.Mask(null, PiiMaskOptions.Default).RedactedText);
    }

    [Fact]
    public async Task Toolbox_PersonalDataMaskOptions_redacts_the_result_and_the_GDPR_audit_and_resists_ReDoS()
    {
        var tool = AIFunctionFactory.Create(
            () => "Klient jan@example.com, tel. +48 601 234 567, NIP 123-456-32-18, nr zlecenia 99999999999, PESEL 44051401458",
            "read_ticket",
            "Odczytuje zgłoszenie");
        var trustedTool = AIFunctionFactory.Create(() => "Wewnętrzne: jan@example.com", "internal_cfg", "Konfiguracja");

        var audit = new RecordingAudit();
        var toolbox = new Toolbox { PersonalDataMaskOptions = PiiMaskOptions.PersonalData }
            .Read(tool, trusted: false)
            .Read(trustedTool, trusted: true);
        var bound = toolbox.For(new ToolContext("firma-a"), audit).Cast<AIFunction>().ToList();
        var output = (await bound[0].InvokeAsync(new AIFunctionArguments(), Ct))?.ToString() ?? "";
        var trustedOut = (await bound[1].InvokeAsync(new AIFunctionArguments(), Ct))?.ToString() ?? "";

        // The result for the model AND the entry in IToolAuditSink are redacted (no raw PII leaks into the audit).
        Assert.Contains("<tool_data", output, StringComparison.Ordinal);
        Assert.Contains("[email]", output, StringComparison.Ordinal);
        Assert.Contains("[phone]", output, StringComparison.Ordinal);
        Assert.Contains("[PESEL]", output, StringComparison.Ordinal);
        Assert.Contains("123-456-32-18", output, StringComparison.Ordinal);
        Assert.Contains("99999999999", output, StringComparison.Ordinal);
        Assert.DoesNotContain("jan@example.com", output, StringComparison.Ordinal);
        Assert.DoesNotContain("44051401458", output, StringComparison.Ordinal);

        var untrustedAudit = audit.Records.Single(r => r.Tool == "read_ticket");
        Assert.NotNull(untrustedAudit.Result);
        Assert.Contains("[email]", untrustedAudit.Result, StringComparison.Ordinal);
        Assert.Contains("[phone]", untrustedAudit.Result, StringComparison.Ordinal);
        Assert.Contains("[PESEL]", untrustedAudit.Result, StringComparison.Ordinal);
        Assert.DoesNotContain("jan@example.com", untrustedAudit.Result, StringComparison.Ordinal);
        Assert.DoesNotContain("601 234 567", untrustedAudit.Result, StringComparison.Ordinal);
        Assert.DoesNotContain("44051401458", untrustedAudit.Result, StringComparison.Ordinal);

        // A trusted: true tool keeps its internal result unchanged.
        Assert.Equal("Wewnętrzne: jan@example.com", trustedOut);

        // Hostile text (110 KB of the repeated string "+1234567890123456789a ") finishes without an exception, in time linear in its length.
        LinearTime.Check("numbers", 5000, static n => string.Concat(Enumerable.Repeat("+1234567890123456789a ", n)),
            static text => Assert.Equal(0, PiiMasker.Audit(text, PiiMaskOptions.StrictPrivacy).TotalMatches));
        LinearTime.Check("e-mail address", 5000, static n => new string('a', n) + "@" + string.Concat(Enumerable.Repeat("b.", n / 10)) + "x",
            static text => PiiMasker.Audit(text, PiiMaskOptions.StrictPrivacy));
    }

    private sealed class RecordingAudit : IToolAuditSink
    {
        public List<ToolAuditRecord> Records { get; } = [];
        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            lock (Records) Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("2200000000000004", false)]
    [InlineData("2220990000000002", false)]
    [InlineData("2221000000000009", true)]
    [InlineData("2720990000000007", true)]
    [InlineData("2721000000000004", false)]
    public void Payment_card_prefix_of_series_2_is_2221_to_2720(string number, bool expected)
    {
        Assert.True(PolishIds.IsValidLuhn(number));
        Assert.Equal(expected, PolishIds.IsValidPaymentCard(number));
    }

    [Theory]
    [InlineData("tel. +48601 234 567", "tel. [phone]")]
    [InlineData("tel. +48601-234-567.", "tel. [phone].")]
    [InlineData("tel. +48601.234.567 rano", "tel. [phone] rano")]
    [InlineData("tel. (+48)601 234 567", "tel. [phone]")]
    [InlineData("tel. +4822 621 00 00", "tel. [phone]")]
    [InlineData("tel. +4930 1234 5678", "tel. [phone]")]
    [InlineData("tel. +48601 234 567 00-950 Warszawa", "tel. [phone] 00-950 Warszawa")]
    [InlineData("tel. +48601 234 567 602 345 678", "tel. [phone] [phone]")]
    [InlineData("termin +2026-12-24", "termin +2026-12-24")]
    [InlineData("-jan.kowalski@firma.pl", "-[email]")]
    [InlineData("_jan.kowalski@firma.pl_", "_[email]_")]
    [InlineData("jan@firma.pl- pilne", "[email]- pilne")]
    [InlineData("...jan@firma.pl-", "...[email]-")]
    [InlineData("firma-jan@firma.pl", "[email]")]
    [InlineData("jan@firma.pl-x.com", "[email]")]
    [InlineData("jan@firma.pl.", "[email].")]
    public void Phone_glued_to_its_country_code_and_email_next_to_punctuation_are_masked(string text, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(text, PiiMaskOptions.PersonalData).RedactedText);

    /// <summary>The default System.Text.Json encoder writes "+" as an escape; the secret ends at the quotation mark, not at the escape.</summary>
    [Theory]
    [InlineData("""{"apiKey":"alpha\u002Bbravo","name":"x"}""", """{"apiKey":"[secret]","name":"x"}""")]
    [InlineData("""{"password":"alpha\/bravo\tcharlie","name":"x"}""", """{"password":"[secret]","name":"x"}""")]
    [InlineData("""{"Authorization":"Bearer abcdef\u002Bghijkl\/mnopqr=","name":"x"}""", """{"Authorization":"Bearer [secret]","name":"x"}""")]
    [InlineData("""{"Ocp-Apim-Subscription-Key":"abcdef\u002Bghijkl\/mnopqr=","name":"x"}""", """{"Ocp-Apim-Subscription-Key":"[secret]","name":"x"}""")]
    [InlineData("""{"apiKey":"alpha+bravo","name":"x"}""", """{"apiKey":"[secret]","name":"x"}""")]
    public void Secret_with_JSON_escapes_is_masked_whole(string text, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(text, PiiMaskOptions.Secrets).RedactedText);

    [Fact]
    public void Masking_of_escaped_text_takes_linear_time()
    {
        LinearTime.Check("hyphens without an address", 5000, static n => string.Concat(Enumerable.Repeat("a-", n)), static text => PiiMasker.Audit(text, PiiMaskOptions.StrictPrivacy));
        LinearTime.Check("quotation marks without a pair", 5000, static n => "\"" + string.Concat(Enumerable.Repeat("\\\"", n)), static text => PiiMasker.Audit(text, PiiMaskOptions.StrictPrivacy));
    }
}

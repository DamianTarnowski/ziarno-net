using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>International phone numbers followed directly by other digits: the whole number is masked and nothing after it is lost.</summary>
public sealed class PhoneMaskingTests
{
    [Theory]
    [InlineData("tel. +48 601 234 567 00-950 Warszawa", "tel. [phone] 00-950 Warszawa", 1)]
    [InlineData("tel. 0048 601 234 567 00-950 Warszawa", "tel. [phone] 00-950 Warszawa", 1)]
    [InlineData("tel. (+48) 601 234 567 05-077 Warszawa", "tel. [phone] 05-077 Warszawa", 1)]
    [InlineData("tel. +48 601 234 567 2026-12-23", "tel. [phone] 2026-12-23", 1)]
    [InlineData("tel. +48 601 234 567 602 345 678", "tel. [phone] [phone]", 2)]
    [InlineData("tel. +48 601 234 567 - 602 345 678", "tel. [phone] - [phone]", 2)]
    [InlineData("tel. +44 20 7946 0958 2026-12-23", "tel. [phone] 2026-12-23", 1)]
    [InlineData("tel. +48 601 234 567 0049 30 1234 5678", "tel. [phone] [phone]", 2)]
    [InlineData("tel. +49 30 12345678", "tel. [phone]", 1)]
    [InlineData("tel. +49 (0)30 12345678 10115 Berlin", "tel. [phone] 10115 Berlin", 1)]
    [InlineData("tel. (+49) 30 12345678, Berlin", "tel. [phone], Berlin", 1)]
    [InlineData("tel. +48 22 6210000 00-950 Warszawa", "tel. [phone] 00-950 Warszawa", 1)]
    [InlineData("growth +12 5 10000 units", "growth +12 5 10000 units", 0)]
    public void International_phone_number_is_masked_also_when_other_digits_follow(string text, string expected, int phones)
    {
        var masked = PiiMasker.Mask(text, PiiMaskOptions.PersonalData);

        Assert.Equal(expected, masked.RedactedText);
        Assert.Equal(phones, masked.CountOf(PiiKind.Phone));
        Assert.Equal(phones, PiiMasker.Audit(text, PiiMaskOptions.PersonalData).CountOf(PiiKind.Phone));
    }

    /// <summary>An unpaired quotation mark (an inch, a cut text) must not hide the escapes of the strings after it.</summary>
    [Theory]
    [InlineData("""ulica 5","tel":"dom\n601 234 567"}""", """ulica 5","tel":"dom\n[phone]"}""")]
    [InlineData("""Rura 5" | {"tel":"dom\n601 234 567"}""", """Rura 5" | {"tel":"dom\n[phone]"}""")]
    [InlineData("Path \"C:\\\n{\"tel\":\"dom\\n601 234 567\"}", "Path \"C:\\\n{\"tel\":\"dom\\n[phone]\"}")]
    public void Phone_after_an_escape_is_masked_also_after_an_unpaired_quotation_mark(string text, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(text, PiiMaskOptions.PersonalData).RedactedText);
}

using System.Text.Json;
using System.Text.RegularExpressions;
using Ziarno.Audit;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>A secret or a number that stands next to other characters disappears as a whole, and an ordinary word stays.</summary>
public sealed class MaskingBoundariesTests
{
    [Theory]
    [InlineData("""{"password": "my'secret123"}""", """{"password": "[secret]"}""")]
    [InlineData("""{"client_secret": "don't_leak_99"}""", """{"client_secret": "[secret]"}""")]
    [InlineData("""Server=db;Password="my'secret123";Database=x""", """Server=db;Password="[secret]";Database=x""")]
    [InlineData("""Server=db;Password='my"secret123';Database=x""", """Server=db;Password='[secret]';Database=x""")]
    [InlineData("""POSTGRES_PASSWORD='my"secret123'""", """POSTGRES_PASSWORD='[secret]'""")]
    public void Password_with_the_other_kind_of_quotation_mark_inside_is_masked(string text, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(text, PiiMaskOptions.Secrets).RedactedText);

    [Theory]
    [InlineData("Smtp__Password=Secret123Word", "Smtp__Password=[secret]")]
    [InlineData("Ziarno__Providers__OpenAI__ApiKey=MySecretKey1234", "Ziarno__Providers__OpenAI__ApiKey=[secret]")]
    [InlineData("Providers__0__ApiKey=MySecretKey1234", "Providers__0__ApiKey=[secret]")]
    [InlineData("APP_AZURE_OPENAI_EU_API_KEY=MySecretKey1234", "APP_AZURE_OPENAI_EU_API_KEY=[secret]")]
    [InlineData("private string _password = \"Secret123Word\";", "private string _password = \"[secret]\";")]
    [InlineData("backup --user=jan --password=Secret123Word", "backup --user=jan --password=[secret]")]
    [InlineData("alias reset-password=\"API_KEY='abc12345' ./reset\"", "alias reset-password=\"API_KEY='[secret]' ./reset\"")]
    [InlineData("reset-password: API_KEY=abc12345", "reset-password: API_KEY=[secret]")]
    [InlineData("reset-password=confirmed", "reset-password=confirmed")]
    [InlineData("nopassword=confirmed", "nopassword=confirmed")]
    public void Key_with_a_longer_name_and_a_command_switch_are_masked(string text, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(text, PiiMaskOptions.Secrets).RedactedText);

    [Theory]
    [InlineData("2026-12-25 4532 0151 1283 0366", "2026-12-25 [card]")]
    [InlineData("25.12.2026 4532 0151 1283 0366", "25.12.2026 [card]")]
    [InlineData("4532 0151 1283 0366 2026-12-25", "[card] 2026-12-25")]
    [InlineData("4532 0151 1283 0366 25.12.2026", "[card] 25.12.2026")]
    [InlineData("4532 0151 1283 0366 12/28 CVV 123", "[card] 12/28 CVV 123")]
    [InlineData("4532-0151-1283-0366 123", "[card] 123")]
    [InlineData("4532 0151 1283 0367 12/28", "4532 0151 1283 0367 12/28")]
    [InlineData("4532 0151 1283 0366 120-456-32-19", "[card] [NIP]")]   // with "120" it also has a valid checksum
    [InlineData("2026-12-25 4532 0151 1283 0366 120-456-32-19", "2026-12-25 [card] [NIP]")]
    [InlineData("4532 0151 1283 0366 120", "[card]")]
    [InlineData("4532 0151 1283 0366 120 12/28", "[card] 12/28")]   // a card with 19 digits
    [InlineData("4532 0151 1283 0366 609 234 567", "[card] [phone]")]   // together with "609" the checksum is right too
    [InlineData("Card 1 4532015112830366", "Card 1 [card]")]
    [InlineData("ul. Polna 12 (22) 123-45-67", "ul. Polna 12 [phone]")]
    [InlineData("ul. Polna 12 601-234-567", "ul. Polna 12 [phone]")]
    [InlineData("601-234-567 00-950 Warszawa", "[phone] 00-950 Warszawa")]
    [InlineData("601 234 567 00-950 Warszawa", "[phone] 00-950 Warszawa")]
    [InlineData("22 123 45 67 00-950 Warszawa", "[phone] 00-950 Warszawa")]
    [InlineData("Turnover 12 601 234 567 zł", "Turnover 12 601 234 567 zł")]
    [InlineData("Turnover 12 601 234 567", "Turnover 12 601 234 567")]
    [InlineData("Turnover 601 234 567 890", "Turnover 601 234 567 890")]
    [InlineData("PL00 1090 4532 0151 1283 0366 2874", "PL00 1090 4532 0151 1283 0366 2874")]
    public void Card_and_phone_next_to_another_number_are_masked_and_an_amount_is_not(string text, string expected) =>
        Assert.Equal(expected, PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy).RedactedText);

    [Theory]
    [InlineData("\\r\\n")]
    [InlineData("\\n")]
    [InlineData("\\r")]
    [InlineData("\r\n")]
    public void Cut_private_key_disappears_with_every_kind_of_line_break(string lineBreak)
    {
        var text = "{\"key\":\"" + string.Join(lineBreak, "-----BEGIN RSA PRIVATE KEY-----", "Proc-Type: 4,ENCRYPTED",
            "DEK-Info: AES-128-CBC,0123456789ABCDEF", "", "MIIEvQIBADANBgkqhkiG9w0BAQEFAAS");

        Assert.Equal("{\"key\":\"[secret]", PiiMasker.Mask(text, PiiMaskOptions.Secrets).RedactedText);
    }

    /// <summary>The case dictionary must not cut an address or a number: the rest ("@kowalski.pl", 22 digits of an account) then went to the model.</summary>
    [Theory]
    [InlineData("Client Jan, e-mail jan@kowalski.pl", "Jan", "kowalski")]
    [InlineData("Client Kowalski, e-mail jan@kowalski.pl", "Kowalski", "jan@")]
    [InlineData("Account PL61 1090 1014 0000 0712 1981 2874, branch 1090", "1090", "1981")]
    [InlineData("Phone: +48 601 234 567, code 601", "601", "234")]
    [InlineData("Contact: Jan, tel. 601-234-567 ext. 5", "Jan, tel. 601-234-567", "Jan")]
    public void Case_dictionary_does_not_cut_an_address_or_a_number(string text, string term, string leak)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("description", text, [new(term, "person")]);

        var rest = Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#");   // the random letters of a marker can also hold "jan"
        Assert.DoesNotContain(leak, rest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(term, rest, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(text, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput(safe).Hash);   // the path to the model accepts the text
    }

    [Fact]
    public void Short_surname_does_not_cut_the_middle_of_ordinary_words()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string text = "Ewa Rak: brakuje kontraktu Raka, lista spraw Rakowi nieznana, Nowakowskiego też brak.";

        var safe = session.Protect("description", text, [new("Ewa", "person"), new("Rak", "person"), new("Lis", "person"), new("Nowakowski", "person")]);

        Assert.Equal("# #: brakuje kontraktu #a, lista spraw #owi nieznana, #ego też brak.",
            Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput("Brakuje kontraktu.").Hash);
        Assert.Throws<LlmException>(() => session.CacheInput("Umowę podpisał Rak."));
        Assert.Throws<LlmException>(() => session.CacheInput("Umowa Raka."));
    }

    /// <summary>Values and numbers that overlap or touch: nothing that a value covered stays, and every marker can be restored.</summary>
    [Theory]
    [InlineData("Jan Nowak <jan@firma.pl>", "# <#>", "Jan Nowak", "Nowak <jan@firma.pl>")]
    [InlineData("ul. Polna 12 601 234 567", "# #", "ul. Polna 12")]
    [InlineData("Jan jan@firma.pl", "Jan #", "Jan [")]
    [InlineData("Rozmawiałem z panem Małym.", "Rozmawiałem z panem #m.", "Mały")]
    [InlineData("Umowa Karpia z Karpiowi.", "Umowa #ia z #iowi.", "Karp")]
    [InlineData("Wniosek pani Babiej.", "Wniosek pani #ej.", "Babi")]
    [InlineData("Dowód osobisty PKO 123456", "Dowód osobisty #", "PKO")]
    [InlineData("Dowód osobisty AB123456", "Dowód osobisty #", "123456")]
    [InlineData("Contact: adam.jan@wp.pl", "Contact: #", "jan@wp.pl")]
    [InlineData("Phone: +48 601 234 567", "Phone: #", "601 234 567")]
    [InlineData("Turnover 12 601 234 567", "Turnover 12 #", "601 234 567")]
    [InlineData("Umowa z \u212Aowalskim", "Umowa z #m", "Kowalski")]   // the Kelvin sign instead of K
    [InlineData("Dowód osobisty ABC123456 Jan Nowak", "Dowód osobisty #", "ABC123456 Jan Nowak")]
    [InlineData("Jan, password: 601 234 567", "#, password: #", "Jan")]
    [InlineData("password: ul. Polna 12 601 234 567", "password: # #", "ul. Polna 12")]
    [InlineData("""{"note":"Jan\npassword: 601 234 567"}""", """{"note":"#\npassword: #"}""", "Jan")]
    [InlineData("""{"note":"Klient:\nRak"}""", """{"note":"Klient:\n#"}""", "Rak")]
    [InlineData("Contact: adam.jan123456@wp.pl", "Contact: #", "jan123456@wp.pl")]
    [InlineData("sprawa nr 44051401359", "#", "sprawa nr 440514")]
    [InlineData("Jan AB123456@firma.pl", "#", "Jan AB123456")]
    [InlineData("Phone: 601 234 567 Jan", "Phone: #", "234 567 Jan")]
    [InlineData("ul. Polna 601 234 567", "ul. #", "Polna 601")]
    [InlineData("4532 0151 1283 0366 120 12/28", "# 12/28", "4532 0151 1283 0366 120")]
    [InlineData("nr AB123456Rak", "##", "nr AB123456", "Rak")]
    [InlineData("601 234 567 601-234-567", "# #")]
    [InlineData("5250001090+48601234567", "##")]
    public void Dictionary_values_next_to_numbers_leave_nothing_behind(string text, string expected, params string[] values)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("description", text, [.. values.Select(value => new AiPseudonymizationTerm(value, "person"))]);

        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
    }

    /// <summary>In JSON a hard space, a plus or a Polish letter can be six characters such as \u00A0. The values are looked for in the decoded text.</summary>
    [Theory]
    [InlineData("""{"phone":"601\u00A0234\u00A0567"}""", """{"phone":"#"}""")]
    [InlineData("""{"path":"a\/b","phone":"\u002B48 601 234 567","fax":"601 234 568"}""", """{"path":"a\/b","phone":"#","fax":"#"}""")]
    [InlineData("""{"note":"ul. Polna 12 601\u0020234\u0020567"}""", """{"note":"# #"}""", "ul. Polna 12", "601 234 567")]
    [InlineData("""{"name":"Micha\u0142 Nowak <jan@firma.pl>"}""", """{"name":"# \u003C#>"}""", "Michał Nowak")]
    [InlineData("""{"raw":"{\"phone\":\"601\\u00A0234\\u00A0567\",\"name\":\"Rak\"}"}""", """{"raw":"{\"phone\":\"#\",\"name\":\"#\"}"}""", "Rak")]
    public void Values_in_JSON_are_found_in_the_decoded_text(string text, string expected, params string[] values)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("description", text, [.. values.Select(value => new AiPseudonymizationTerm(value, "dictionary"))]);

        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(values.Length, session.Counts.GetValueOrDefault("dictionary"));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        if (!text.Contains("raw", StringComparison.Ordinal))
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(text), JsonElement.Parse(session.RestoreText(safe))));
    }

    /// <summary>A marker hidden behind an escape sequence of JSON is refused like a plain one, and JSON nested very deep is not expanded.</summary>
    [Fact]
    public void Hidden_marker_and_deeply_nested_JSON_are_refused()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var nested = "\"\\u0052ak\"";
        for (var i = 0; i < 12; i++) nested = "\"" + nested.Replace("\\", "\\u005C", StringComparison.Ordinal).Replace("\"", "\\u0022", StringComparison.Ordinal) + "\"";

        Assert.Throws<LlmException>(() => session.Protect("description", """{"a":"\u005B[ZP_kowalskikowalskikowa]] Rak"}""", [new("Rak", "person"), new("kowalski", "person")]));
        Assert.Throws<LlmException>(() => session.Protect("description", nested, [new("Rak", "person")]));
    }

    /// <summary>The application restores a field by the category from its dictionary, also when a rule recognizes the same value.</summary>
    [Theory]
    [InlineData("jan@example.com", "jan@example.com")]
    [InlineData("601 234 567", "601 234 567")]
    [InlineData("Dowód osobisty ABC123456", "ABC123456")]
    public void Dictionary_value_keeps_its_category(string text, string value)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var marker = session.Protect("contact", text, [new(value, "recipient")])[^27..];

        var restored = session.RestoreJson(JsonSerializer.SerializeToElement(marker), JsonSerializer.SerializeToElement(new { type = "string" }),
            new Dictionary<string, AiPseudonymizationField> { [""] = new("contact", "recipient") });
        Assert.Equal(value, restored.GetString());
        Assert.Equal(new Dictionary<string, int> { ["recipient"] = 1 }, session.Counts);
    }

    [Fact]
    public void Bracket_at_the_end_of_a_text_is_not_a_cut_marker()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string text = "Solve for x ∈ [0, 5[";

        Assert.NotEmpty(session.CacheInput(session.Protect("task", text)).Hash);
        Assert.Equal(text, session.RestoreText(text));
        Assert.Throws<LlmException>(() => session.RestoreText("Client [["));
    }

    /// <summary>A text that only looks like a marker is ordinary text, and a name inside it is still replaced.</summary>
    [Fact]
    public void Text_like_a_marker_in_other_letter_case_does_not_break_the_dictionary()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string text = "Kowalski typed [[zp_abcdefghijklmnopqrst]] here.";

        var safe = session.Protect("description", text, [new("Kowalski", "person")]);

        Assert.DoesNotContain("Kowalski", safe, StringComparison.Ordinal);
        Assert.EndsWith(" typed [[zp_abcdefghijklmnopqrst]] here.", safe, StringComparison.Ordinal);
        Assert.Equal(text, session.RestoreText(safe));
    }

    [Theory]
    [InlineData("Revenue 1000 PLN -500 PLN", true)]
    [InlineData("1000 zł -500 zł", true)]
    [InlineData("1000 -500 zł", true)]
    [InlineData("1000 PLN - 500 PLN", false)]
    [InlineData("1000-500 zł", false)]
    public void Confidential_negative_amount_after_another_amount_is_found(string text, bool negative)
    {
        var found = ConfidentialTextReview.Check(text, new Dictionary<string, string>(), new Dictionary<string, string>(),
            new Dictionary<string, decimal> { ["correction"] = -500m }).Findings;

        Assert.Equal(negative ? ["-500"] : [], found.Select(f => text.Substring(f.Start, f.Length)[..4]));
    }
}

[Collection(nameof(TimingSensitiveCollection))]
public sealed class MaskingTimeTests
{
    /// <summary>A name that is not a key ("x-passwd=") must not cost a search through the thousands of characters after it.</summary>
    [Theory]
    [InlineData("x-passwd=\\\"")]
    [InlineData("x-passwd=")]
    public void Time_with_many_names_that_are_not_keys_grows_with_the_length(string name) =>
        LinearTime.Check(name, 8_000, length => string.Concat(Enumerable.Repeat(name, length / name.Length)),
            text => Assert.False(PiiMasker.Audit(text, PiiMaskOptions.Secrets).HasMatches));
}

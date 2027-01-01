using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ziarno.Audit;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>A secret or a number that stands next to other characters disappears as a whole, and an ordinary word stays.</summary>
public sealed class MaskingBoundariesTests
{
    [Theory]
    [InlineData("tel. 601 234 567-biuro", "tel. #-biuro")]
    [InlineData("TEL: 22 123 45 67-kontakt", "TEL: #-kontakt")]
    [InlineData("tel. 601-234-567-praca", "tel. #-praca")]
    [InlineData("tel. (22) 123-45-67-Polna 123/4", "tel. #-Polna 123/4")]
    [InlineData("nr telefonu: 601 234 567- oddział", "nr telefonu: #- oddział")]
    [InlineData("tel. 601 234 567 602 345 678-biuro", "tel. # #-biuro")]
    [InlineData("tel. 22 123 45 67 601-234-567-wew. 123", "tel. # #-wew. 123")]
    [InlineData("fax: 22-123-45-67-Łódź", "fax: #-Łódź")]
    [InlineData("faks:\t22 123 45 67-centrala", "faks:\t#-centrala")]
    [InlineData("GSM: 601\u00a0234\u00a0567-praca", "GSM: #-praca")]
    [InlineData("phone: 601 234 567-office", "phone: #-office")]
    [InlineData("Telephone: 22 123 45 67-enquiries", "Telephone: #-enquiries")]
    [InlineData("mobile=601-234-567-work", "mobile=#-work")]
    [InlineData("tel. +48 601 234 567-biuro", "tel. #-biuro")]
    [InlineData("Ref. 601-234-567-ABC", "Ref. 601-234-567-ABC")]
    [InlineData("Kod 22-123-45-67-WAW", "Kod 22-123-45-67-WAW")]
    [InlineData("hotel: 601-234-567-biuro", "hotel: 601-234-567-biuro")]
    [InlineData("Numer 601 234 567-123", "Numer 601 234 567-123")]
    [InlineData("Numer 601-234-567-123-456-789", "Numer 601-234-567-123-456-789")]
    [InlineData("Stan 125 000 500 szt.", "Stan 125 000 500 szt.")]
    public void A_hyphenated_note_does_not_hide_a_labeled_phone(string text, string expected) =>
        CheckProtectedPhones(text, expected);

    [Theory]
    [InlineData("tel. 601234567", "tel. #")]
    [InlineData("nr telefonu: 601234567", "nr telefonu: #")]
    [InlineData("GSM 601234567-kontakt", "GSM #-kontakt")]
    [InlineData("faks: 221234567", "faks: #")]
    [InlineData("phone: 601234567", "phone: #")]
    [InlineData("telephone = 221234567", "telephone = #")]
    [InlineData("Mobile 601234567-work", "Mobile #-work")]
    [InlineData("telefon:\u202F601234567", "telefon:\u202F#")]
    [InlineData("tel. 601234567 i faks 221234567", "tel. # i faks #")]
    [InlineData("tel. 601234567 wew. 123", "tel. # wew. 123")]
    [InlineData("tel. 600000000", "tel. #")]
    [InlineData("tel. 600 000 000", "tel. #")]
    [InlineData("tel. 600 000 000 PLN", "tel. 600 000 000 PLN")]
    [InlineData("tel. 601234567,00 zł", "tel. 601234567,00 zł")]
    [InlineData("telefon: 6012345670", "telefon: 6012345670")]
    [InlineData("hotel: 601234567", "hotel: 601234567")]
    [InlineData("nr. 601234567", "nr. 601234567")]
    [InlineData("Wynik 601234567", "Wynik 601234567")]
    [InlineData("ID: 601234567-sku", "ID: 601234567-sku")]
    [InlineData("sklep-mobile-601234567", "sklep-mobile-601234567")]
    public void A_compact_domestic_phone_needs_a_phone_label(string text, string expected) =>
        CheckProtectedPhones(text, expected);

    [Fact]
    public void A_phone_label_distinguishes_a_phone_from_the_same_company_number()
    {
        const string text = "tel. 123456785, REGON 123456785";
        var personal = PiiMasker.Mask(text, PiiMaskOptions.PersonalData);
        Assert.Equal($"tel. {PiiMasker.PhonePlaceholder}, REGON 123456785", personal.RedactedText);
        var strict = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(1, strict.CountOf(PiiKind.Phone));
        Assert.Equal(1, strict.CountOf(PiiKind.Regon));
    }

    [Theory]
    [InlineData("Wyłączono telefon. 123456785 to REGON spółki.")]
    [InlineData("Zmienił telefon. 100 000 000 to limit.")]
    [InlineData("Sprawdzam numer telefonu. 123456785 to REGON.")]
    [InlineData("T-Mobile 123456785")]
    [InlineData("T-Mobile: 100 000 000")]
    [InlineData("sklep-mobile: 601234567")]
    [InlineData("sklep\u2011mobile 601234567")]
    [InlineData("Lost phone. 601234567 is the reference.")]
    [InlineData("Nowy faks. 600 000 000 to limit.")]
    public void The_end_of_a_sentence_and_a_brand_are_not_phone_labels(string text)
    {
        Assert.Equal(text, PiiMasker.Mask(text, PiiMaskOptions.PersonalData).RedactedText);
        var strict = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(0, strict.CountOf(PiiKind.Phone));
        if (text.Contains("123456785", StringComparison.Ordinal))
            Assert.Equal(1, strict.CountOf(PiiKind.Regon));
    }

    [Theory]
    [InlineData("nr faksu: 221234567", "nr faksu: #")]
    [InlineData("Nr faxu 22 123 45 67-kontakt", "Nr faxu #-kontakt")]
    [InlineData("-tel. 601234567", "-tel. #")]
    [InlineData("tel.: 601234567", "tel.: #")]
    [InlineData("telephone: 221234567", "telephone: #")]
    public void A_full_fax_label_or_telephone_abbreviation_identifies_a_number(string text, string expected) =>
        CheckProtectedPhones(text, expected);

    [Theory]
    [InlineData("tel. 601234567 15/03/2026", "tel. # 15/03/2026")]
    [InlineData("tel. 600 000 000 12,50 zł", "tel. # 12,50 zł")]
    [InlineData("tel. 601234567 0,50", "tel. # 0,50")]
    [InlineData("GSM 601234567\u00A022.50 EUR", "GSM #\u00A022.50 EUR")]
    [InlineData("tel. 601234567 2026-03-15", "tel. # 2026-03-15")]
    [InlineData("tel. 600 000 000 15.03.2026", "tel. # 15.03.2026")]
    [InlineData("GSM 601 234 567 602 345 678 12,50", "GSM # # 12,50")]
    [InlineData("tel. 600 000 000 000 zł", "tel. 600 000 000 000 zł")]
    public void The_labeled_phone_preserves_a_date_or_an_amount_that_follows(string text, string expected) =>
        CheckProtectedPhones(text, expected);

    [Theory]
    [InlineData("faks:\t22 123 45 67-centrala", "faks:\t#-centrala")]
    [InlineData("telefon:\u202F601234567", "telefon:\u202F#")]
    public void A_label_and_a_phone_are_checked_in_decoded_json_text(string text, string expected)
    {
        var input = JsonSerializer.Serialize(new { value = text });
        var masked = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        Assert.Equal(1, PiiMasker.Audit(input, PiiMaskOptions.PersonalData).CountOf(PiiKind.Phone));
        var read = JsonElement.Parse(masked.RedactedText).GetProperty("value").GetString()!;
        Assert.Equal(expected, read.Replace(PiiMasker.PhonePlaceholder, "#", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tel. 5261040828", PiiKind.Nip)]
    [InlineData("tel. 44051401458", PiiKind.Pesel)]
    [InlineData("tel. 500 514 014 59", PiiKind.Pesel)]
    public void A_longer_identifier_is_not_cut_to_nine_digits(string text, PiiKind kind)
    {
        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(1, result.CountOf(kind));
        Assert.Equal(1, result.TotalMatches);
    }

    [Theory]
    [InlineData("""{"phone":"601234567"}""", "601234567", "")]
    [InlineData("""{"tel":"601 234 567-biuro"}""", "601 234 567", "-biuro")]
    [InlineData("""{"telefon":"6\u00301234567"}""", "601234567", "")]
    [InlineData("""{"TeL":"22\u0020123 45 67-kontakt"}""", "22 123 45 67", "-kontakt")]
    [InlineData("""{"\u0074el":"601234567"}""", "601234567", "")]
    [InlineData("""{"fax":"221234567"}""", "221234567", "")]
    [InlineData("""{"phoneNumber": "601234567"}""", "601234567", "")]
    [InlineData("""{"nr telefonu":"600 000 000"}""", "600 000 000", "")]
    [InlineData("""{"telephone": "601 234 567 602 345 678-work"}""", "601 234 567 602 345 678", "-work")]
    public void A_phone_field_gives_its_string_value_the_same_context_as_a_label(string json, string number, string tail)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var result = PiiMasker.Mask(json, PiiMaskOptions.PersonalData);
        var count = number.Length > 16 ? 2 : 1;
        var expected = string.Join(" ", Enumerable.Repeat(PiiMasker.PhonePlaceholder, count)) + tail;
        Assert.Equal(expected, JsonElement.Parse(result.RedactedText).EnumerateObject().Single().Value.GetString());
        Assert.Equal(count, result.CountOf(PiiKind.Phone));
        Assert.Throws<LlmException>(() => session.CacheInput(json));
        var safe = session.Protect("entry", json);
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(safe).EnumerateObject().Single().Value.GetString()!,
            @"\[\[ZP_[a-z]{20}\]\]", PiiMasker.PhonePlaceholder));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(json), JsonElement.Parse(session.RestoreText(safe))));
    }

    [Theory]
    [InlineData("""{"tel":601234567}""")]
    [InlineData("""{"phone": 601234567}""")]
    [InlineData("""{"telefon":600000000}""")]
    [InlineData("""{"\u0074el":601234567}""")]
    public void A_numeric_phone_field_round_trips_as_a_number(string json)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var result = PiiMasker.Mask(json, PiiMaskOptions.PersonalData);
        Assert.Equal(PiiMasker.PhonePlaceholder, JsonElement.Parse(result.RedactedText).EnumerateObject().Single().Value.GetString());
        Assert.Throws<LlmException>(() => session.CacheInput(json));
        var safe = session.Protect("entry", json);
        Assert.Equal(JsonValueKind.String, JsonElement.Parse(safe).EnumerateObject().Single().Value.ValueKind);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(json), JsonElement.Parse(session.RestoreText(safe))));
    }

    [Theory]
    [InlineData("""{"id":"601234567","phone":null,"n":601234567}""")]
    [InlineData("""{"telephone":false,"fax":"text","price":600000000}""")]
    [InlineData("""{"mobilePrice":601234567,"telCount":601234567}""")]
    [InlineData("""{"tel":600000000.5,"phone":601234567e-5}""")]
    [InlineData("""{"hotel":"601234567","name":"mobile","ref":"601234567"}""")]
    [InlineData("""{"phone":{"id":"601234567"}}""")]
    [InlineData("""{"phone":"601234567,00 zł"}""")]
    public void A_phone_field_does_not_assign_its_label_to_other_values(string json)
    {
        Assert.Equal(json, PiiMasker.Mask(json, PiiMaskOptions.PersonalData).RedactedText);
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        Assert.Equal(json, session.Protect("entry", json));
    }

    [Fact]
    public void A_dictionary_entry_cannot_split_a_phone_label_inside_a_nested_record()
    {
        const string input = """{"phone":"6\u00301234567"}""";
        var wire = JsonSerializer.Serialize(new { item = input, refNo = "nothing" });
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("entry", wire, [new("12345", "piece")]);
        var inner = JsonElement.Parse(safe).GetProperty("item").GetString()!;
        Assert.Matches(@"^\[\[ZP_[a-z]{20}\]\]$", JsonElement.Parse(inner).GetProperty("phone").GetString()!);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        var restored = JsonElement.Parse(session.RestoreText(safe)).GetProperty("item").GetString()!;
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(input), JsonElement.Parse(restored)));
    }

    [Theory]
    [InlineData("phone123456789", "phone123456789")]
    [InlineData("mobile123456785", "mobile123456785")]
    [InlineData("mobile123456789abc", "mobile123456789abc")]
    [InlineData("mobile: 600000000GB", "mobile: 600000000GB")]
    [InlineData("phone: 123456789A", "phone: 123456789A")]
    [InlineData("phone: 123456789B01", "phone: 123456789B01")]
    [InlineData("phone: 123456789_ref", "phone: 123456789_ref")]
    [InlineData("tel.601234567", "tel.#")]
    [InlineData("tel. 601234567wew. 15", "tel. #wew. 15")]
    [InlineData("phone: 601234567ext. 22", "phone: #ext. 22")]
    [InlineData("tel. 601 234 567nr", "tel. #nr")]
    [InlineData("Tel. 601-234-567PL", "Tel. #PL")]
    [InlineData("GSM601-234-567", "GSM#")]
    [InlineData("phone: 601234567-123-456", "phone: 601234567-123-456")]
    public void A_compact_number_does_not_cut_a_single_alphanumeric_identifier(string text, string expected) =>
        CheckProtectedPhones(text, expected);

    [Theory]
    [InlineData("""{"phone":["601234567","602345678"]}""", 2)]
    [InlineData("""{"tel":[601234567]}""", 1)]
    [InlineData("""{"telefony":[601234567,"601234567",null]}""", 2)]
    [InlineData("""{"phones":[true," 601234567",{"ref":601234567},"221234567"]}""", 2)]
    [InlineData("""{"phoneNumbers":["6\u00301234567",602345678]}""", 2)]
    [InlineData("""{"phone_numbers":[{"fax":[221234567]}, "601234567", {"id":"601234567"}]}""", 2)]
    [InlineData("""{"imię":"Łucja 🎯","tel":601234567,"phone":"601234567"}""", 2)]
    [InlineData("""{"phone":[[],{"code":"601234567"},["601234567"]],"numbers":[601234567]}""", 0)]
    public void A_phone_array_protects_only_its_direct_numbers_and_strings(string input, int count)
    {
        var result = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        Assert.Equal(count, result.CountOf(PiiKind.Phone));
        Assert.Equal(count, result.TotalMatches);
        Assert.Equal(input, PiiMasker.Mask(input, PiiMaskOptions.PersonalData with { Phone = false }).RedactedText);
        _ = JsonElement.Parse(result.RedactedText);

        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("entry", input);
        Assert.Equal(count, Regex.Count(safe, @"\[\[ZP_[a-z]{20}\]\]"));
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(input), JsonElement.Parse(session.RestoreText(safe))));
    }

    [Theory]
    [InlineData("601234567")]
    [InlineData("12345")]
    public void Numeric_and_quoted_phones_in_nested_arrays_retain_their_own_types(string term)
    {
        const string input = """{"imię":"Łucja 🎯","tel":[601234567,"601234567"],"refs":[42]}""";
        var wire = JsonSerializer.Serialize(new { item = input });
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var masked = session.Protect("entry", wire, [new(term, "contact")]);
        var inner = JsonElement.Parse(JsonElement.Parse(masked).GetProperty("item").GetString()!);
        var phones = inner.GetProperty("tel");
        Assert.Matches(@"^\[\[ZP_[a-z]{20}\]\]$", phones[0].GetString()!);
        Assert.Matches(@"^\[\[ZP_[a-z]{20}\]\]$", phones[1].GetString()!);
        Assert.NotEqual(phones[0].GetString(), phones[1].GetString());
        Assert.NotEmpty(session.CacheInput(masked).Hash);
        var restored = JsonElement.Parse(session.RestoreText(masked)).GetProperty("item").GetString()!;
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(input), JsonElement.Parse(restored)));
    }

    [Theory]
    [InlineData("\"2026-12-26T10:00:00Z\"", 1)]
    [InlineData("""{"id":42,"name":"text"}""", 1)]
    [InlineData("""{"id":42,"phone":"absent"}""", 4)]
    [InlineData("""{"id":42,"phone":""}""", 4)]
    public void The_phone_scan_does_not_rebuild_a_large_array_of_unrelated_values(string row, int limit)
    {
        var input = "[" + string.Join(',', Enumerable.Repeat(row, 4000)) + "]";
        _ = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(input, result.RedactedText);
        Assert.False(result.HasMatches);
        Assert.True(allocated < (long)limit * input.Length, $"Allocated {allocated} bytes for {input.Length} characters.");
    }

    [Theory]
    [InlineData("""{"phone":"user@example.org"}""")]
    [InlineData("""{"phone":"user\u0040example.org"}""")]
    public void Skipping_an_empty_phone_scan_keeps_other_detectors_active(string input)
    {
        var result = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        Assert.Equal(PiiMasker.EmailPlaceholder, JsonElement.Parse(result.RedactedText).GetProperty("phone").GetString());
        Assert.Equal(1, result.TotalMatches);
        Assert.Equal(0, result.CountOf(PiiKind.Phone));
    }

    [Theory]
    [InlineData("PL 500 514 014 6", "PL 500 514 014 6")]
    [InlineData("VAT: PL 500 514 014 6", "VAT: PL 500 514 014 6")]
    [InlineData("NIP-PL 500 514 014 6", "NIP-PL 500 514 014 6")]
    [InlineData("NIP: PL 525 000 109 0", "NIP: nip")]
    [InlineData("PL 525 000 109 0", "nip")]
    [InlineData("example.PL 601 234 567 12", "example.PL phone 12")]
    [InlineData("500 514 014 59,00", "pesel,00")]
    [InlineData("500 514 014 59,00\\tkg", "phone 59,00\\tkg")]
    public void The_tax_prefix_is_a_word_not_a_domain_suffix(string text, string expected)
    {
        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        var display = result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "phone", StringComparison.Ordinal)
            .Replace(PiiMasker.PeselPlaceholder, "pesel", StringComparison.Ordinal)
            .Replace(PiiMasker.NipPlaceholder, "nip", StringComparison.Ordinal);
        Assert.Equal(expected, display);
    }

    [Theory]
    [InlineData("firma.pl 601 234 567 12", "firma.pl # 12")]
    [InlineData("firma.pl 500 514 014 04/2026", "firma.pl # 04/2026")]
    [InlineData("firma.pl 500 514 014 04.05.2026", "firma.pl # 04.05.2026")]
    [InlineData("NIP: PL 500 514 014 6", "NIP: PL 500 514 014 6")]
    [InlineData("NIP#PL 500 514 014 6", "NIP#PL 500 514 014 6")]
    [InlineData("tel: 500 514 014 59,00", "tel: # 59,00")]
    [InlineData("tel: 525 000 109 0,50", "tel: # 0,50")]
    [InlineData("500 514 014 59,5 kg", "# 59,5 kg")]
    [InlineData("525 000 109 0,50 szt.", "# 0,50 szt.")]
    [InlineData("500 514 014 59,00\\u00A0z\\u0142", "# 59,00\\u00A0z\\u0142")]
    [InlineData("500 514 014 59,00\u202Fzł", "# 59,00\u202Fzł")]
    [InlineData("500 514 014 59,5\u00A0kg", "# 59,5\u00A0kg")]
    public void The_country_suffix_of_a_domain_is_not_a_tax_label_and_a_price_stays_with_its_unit(string text, string expected)
    {
        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "#", StringComparison.Ordinal));
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var plain = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));

        Assert.Equal(expected, Regex.Replace(plain, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(json).GetProperty("text").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(plain));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(json)).GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("440-514-014-58,100", "pesel,100")]
    [InlineData("440-514-014-58/2026", "pesel/2026")]
    [InlineData("022 101 000 15,100", "pesel,100")]
    [InlineData("NIP PL 525 000 109 0,100", "NIP nip,100")]
    [InlineData("NIP PL 525 000 109 0/2026", "NIP nip/2026")]
    [InlineData("NIP PL 525 000 109 0-100", "NIP nip-100")]
    [InlineData("NIP: PL 500 514 014 6", "NIP: PL 500 514 014 6")]
    [InlineData("NIP. PL 500 514 014 6", "NIP. PL 500 514 014 6")]
    [InlineData("NIP#PL 500 514 014 6", "NIP#PL 500 514 014 6")]
    [InlineData("PESEL: 500 514 014 59,00 zł", "PESEL: pesel,00 zł")]
    [InlineData("NIP: PL 525 000 109 0,10 EUR", "NIP: nip,10 EUR")]
    [InlineData("500 514 014 04.05.2026", "phone 04.05.2026")]
    [InlineData("500 514 014 04/05/2026", "phone 04/05/2026")]
    [InlineData("500 514 014 04/2026", "phone 04/2026")]
    [InlineData("500 514 014 59,100", "pesel,100")]
    public void CSV_punctuation_does_not_cancel_an_identifier_unless_a_phone_really_matches(string input, string expected)
    {
        var result = PiiMasker.Mask(input, PiiMaskOptions.StrictPrivacy);
        var display = result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "phone", StringComparison.Ordinal)
            .Replace(PiiMasker.PeselPlaceholder, "pesel", StringComparison.Ordinal)
            .Replace(PiiMasker.NipPlaceholder, "nip", StringComparison.Ordinal);
        Assert.Equal(expected, display);
    }

    [Theory]
    [InlineData("4532 0151 1283 0366\u00A04532-0151-1283-0366Małypaszport", "#\u00A0#Małypaszport")]
    [InlineData("4532 0151 1283 0366 4532-0151-1283-0366Nowak", "# #Nowak")]
    [InlineData("4532 0151 1283 0366 4532-0151-1283-0366A", "# 4532-0151-1283-0366A")]
    [InlineData("4532-0151-1283-0366-4532-0151-1283-0366A", "4532-0151-1283-0366-4532-0151-1283-0366A")]
    public void Text_after_a_card_in_another_column_does_not_hide_the_preceding_card(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var plain = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));

        Assert.Equal(expected, Regex.Replace(plain, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(json).GetProperty("text").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(plain));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(json)).GetProperty("text").GetString());
        Assert.NotEmpty(session.CacheInput(plain).Hash);
        Assert.NotEmpty(session.CacheInput(json).Hash);
    }

    [Fact]
    public void Bracketed_labels_in_quoted_text_are_not_parsed_as_numeric_JSON_arrays()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var input = "[" + string.Join(',', Enumerable.Repeat("\"[S1]\"", 4096)) + "]";
        AiPseudonymizationTerm[] terms = [new("Kowalski", "name")];
        _ = session.Protect("doc", """["[S1]"]""", terms);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var safe = session.Protect("doc", input, terms);

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(input, safe);
        Assert.True(bytes < 200L * input.Length, $"Allocated {bytes} bytes for {input.Length} characters.");
    }

    [Theory]
    [InlineData("440-514-014-58 123-45-67", "pesel 123-45-67")]
    [InlineData("022 101 000 15 123 45 67", "pesel 123 45 67")]
    [InlineData("500 514 014 59 123 45 67", "phone phone")]
    [InlineData("500 514 014 59-100", "phone 59-100")]
    [InlineData("500 514 014 59,00 zł", "phone 59,00 zł")]
    [InlineData("500 514 014 5,50 zł", "phone 5,50 zł")]
    [InlineData("500 514 014 05.05.2026", "phone 05.05.2026")]
    [InlineData("NIP PL 500 514 014 6", "NIP PL 500 514 014 6")]
    [InlineData("NIP PL 525 000 109 0", "NIP nip")]
    public void Only_a_complete_pair_of_phones_takes_precedence_over_a_verified_identifier(string input, string expected)
    {
        var result = PiiMasker.Mask(input, PiiMaskOptions.StrictPrivacy);
        var display = result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "phone", StringComparison.Ordinal)
            .Replace(PiiMasker.PeselPlaceholder, "pesel", StringComparison.Ordinal)
            .Replace(PiiMasker.NipPlaceholder, "nip", StringComparison.Ordinal);
        Assert.Equal(expected, display);
    }

    [Theory]
    [InlineData("+100200300+200300400+500 PLN")]
    [InlineData("+100200300+500 PLN")]
    [InlineData("+100200300+5,50 EUR")]
    [InlineData("+100200300+500+125 USD")]
    [InlineData("4532-0151-1283-0366-4532-0151-1283-0365007A")]
    [InlineData("4532-0151-1283-0366-4532-0151-1283-0366A")]
    public void An_explicit_unit_or_code_suffix_belongs_to_the_whole_expression(string input)
    {
        var options = new PiiMaskOptions { Phone = true, PaymentCards = true, Accounts = false, Pesel = false, Tokens = false };
        Assert.Equal(input, PiiMasker.Mask(input, options).RedactedText);
    }

    [Theory]
    [InlineData("440-514-014-58 500 PLN", "pesel 500 PLN")]
    [InlineData("525-000-109-0 500 PLN", "nip 500 PLN")]
    [InlineData("500 514 014 59 500 PLN", "pesel 500 PLN")]
    [InlineData("440 514 014 58 250,00 zł", "pesel 250,00 zł")]
    [InlineData("525 000 109 0 100 000 PLN", "nip 100 000 PLN")]
    [InlineData("PESEL 500 514 014 58", "PESEL 500 514 014 58")]
    [InlineData("NIP 500 514 014 6", "NIP 500 514 014 6")]
    [InlineData("500 514 014 58", "phone 58")]
    [InlineData("500 514 014 6", "phone 6")]
    [InlineData("500 514 014 59 123 45 67", "phone phone")]
    [InlineData("Kod 500 514 014 58", "Kod 500 514 014 58")]
    public void A_confirmed_identifier_precedes_a_three_digit_amount_while_invalid_explicit_IDs_stay_literal(string input, string expected)
    {
        var result = PiiMasker.Mask(input, PiiMaskOptions.StrictPrivacy);
        var display = result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "phone", StringComparison.Ordinal)
            .Replace(PiiMasker.PeselPlaceholder, "pesel", StringComparison.Ordinal)
            .Replace(PiiMasker.NipPlaceholder, "nip", StringComparison.Ordinal);
        Assert.Equal(expected, display);
    }

    [Theory]
    [InlineData("4532-0151-1283-0366-4532-0151-1283-0365007", "#-#", true)]
    [InlineData("4532-0151-1283-0365007-4532-0151-1283-0366", "#-#", true)]
    [InlineData("4532-0151-1283-0366-1000-2000-3000-4000", "4532-0151-1283-0366-1000-2000-3000-4000", false)]
    [InlineData("1000-2000-3000-4000-4532-0151-1283-0366", "1000-2000-3000-4000-4532-0151-1283-0366", false)]
    [InlineData("4532-0151-1283-0366-4532-0151-1283-0366", "#-#", false)]
    public void The_end_of_an_identifier_is_not_the_middle_of_a_longer_card(string input, string expected, bool validate)
    {
        var options = new PiiMaskOptions { Accounts = false, PaymentCards = true, ValidateChecksums = validate };
        var result = PiiMasker.Mask(input, options);
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PaymentCardPlaceholder, "#", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("+100200300+200300400 PLN", "+100200300+200300400 PLN")]
    [InlineData("+100200300+200300400PLN", "+100200300+200300400PLN")]
    [InlineData("+100200300e5", "+100200300e5")]
    [InlineData("+100200300E-5", "+100200300E-5")]
    [InlineData("+100200300ms", "+100200300ms")]
    [InlineData("(a+b)+200300400+300400500", "(a+b)+200300400+300400500")]
    [InlineData("+48601234567nr", "#nr")]
    [InlineData("Telefon +48601234567kontakt", "Telefon #kontakt")]
    [InlineData("+48601234567+48602345678", "##")]
    [InlineData("tel. +48601234567", "tel. #")]
    public void Signed_numbers_with_a_unit_are_not_phones(string input, string expected)
    {
        var result = PiiMasker.Mask(input, new PiiMaskOptions { Phone = true, Pesel = false, Accounts = false, Tokens = false });
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "#", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Folder \"C:\\temp 440514\u00a001359\" koniec.")]
    [InlineData("Folder \"C:\\temp 440514\u202f01359\" koniec.")]
    public void Hard_spaces_within_an_identifier_in_a_quoted_path_are_restored(string text)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("doc", text);
        Assert.DoesNotContain("01359", safe, StringComparison.Ordinal);
        Assert.Equal(text, session.RestoreText(safe));
    }

    [Theory]
    [InlineData("512-234-568 8 szt.", "phone 8 szt.")]
    [InlineData("500-514-014 59 zł", "phone 59 zł")]
    [InlineData("440 514 014 58 2026-05-01", "pesel 2026-05-01")]
    [InlineData("525 000 109 0 1000 PLN", "nip 1000 PLN")]
    [InlineData("500 514 014 59 2026-05-01", "pesel 2026-05-01")]
    [InlineData("440-514-014-58 1000 PLN", "pesel 1000 PLN")]
    [InlineData("525-000-109-0 2026-12-25", "nip 2026-12-25")]
    [InlineData("601 234 567 22 123 45 67", "phone phone")]
    [InlineData("601-234-567 1000 PLN", "phone 1000 PLN")]
    public void Separators_distinguish_a_phone_followed_by_a_quantity_from_an_identifier(string text, string expected)
    {
        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        var display = result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "phone", StringComparison.Ordinal)
            .Replace(PiiMasker.PeselPlaceholder, "pesel", StringComparison.Ordinal)
            .Replace(PiiMasker.NipPlaceholder, "nip", StringComparison.Ordinal);
        Assert.Equal(expected, display);
    }

    [Theory]
    [InlineData("4532-0151-1283-0366-1000-2000-3000-4000", "4532-0151-1283-0366-1000-2000-3000-4000")]
    [InlineData("1000-2000-3000-4000-4532-0151-1283-0366", "1000-2000-3000-4000-4532-0151-1283-0366")]
    [InlineData("4532-0151-1283-0366-4532-0151-1283-0366", "#-#")]
    [InlineData("4532 0151 1283 0366 3782 822463 10005", "# #")]
    [InlineData("3782 822463 10005 4532 0151 1283 0366", "# #")]
    [InlineData("3782 822463 10005 3782 822463 10005", "# #")]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366120", "# #")]
    [InlineData("4532 0151 1283 0366120 4532 0151 1283 0366", "# #")]
    [InlineData("61 1090 1014 0000 0712 1981 2874", "61 1090 1014 0000 0712 1981 2874")]
    public void Adjacent_card_formats_and_long_hyphenated_codes_are_not_interchangeable(string input, string expected)
    {
        var result = PiiMasker.Mask(input, new PiiMaskOptions { Accounts = false, PaymentCards = true });
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PaymentCardPlaceholder, "#", StringComparison.Ordinal));
        Assert.Equal(expected.Count(ch => ch == '#'), result.CountOf(PiiKind.PaymentCard));
    }

    [Theory]
    [InlineData("100200300+200300400+300400500", "100200300+200300400+300400500")]
    [InlineData("x+200300400+300400500", "x+200300400+300400500")]
    [InlineData("x+200300400+300400500+300400500", "x+200300400+300400500+300400500")]
    [InlineData("+48601234567+48602345678+48603456789", "###")]
    [InlineData("Tel. +48601234567+48602345678", "Tel. ##")]
    public void A_sum_of_large_integers_is_not_a_sequence_of_international_phones(string text, string expected)
    {
        var result = PiiMasker.Mask(text, new PiiMaskOptions { Phone = true, Pesel = false, Accounts = false, Tokens = false });
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PhonePlaceholder, "#", StringComparison.Ordinal));
        Assert.Equal(expected.Count(ch => ch == '#'), result.CountOf(PiiKind.Phone));
    }

    [Theory]
    [InlineData("Dopisano \"C:\\temp faktura\u00a0440514 01359\u00a0\"Alfa\" sp. z o.o.")]
    [InlineData("Kowalskiegonr\"C:\\temp faktura\u00a0440514 01359\u00a0\"Alfa\" sp. z o.o.")]
    [InlineData("Folder \"C:\\backup 440514 01359\u202fJan\" koniec.")]
    [InlineData("Folder \"C:\\temp 440514 01359\u00a0pomiędzy\u00a05250001090\" koniec.")]
    public void Masking_inside_a_quoted_path_in_prose_keeps_the_unmodified_spaces(string text)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));

        Assert.DoesNotContain("01359", safe, StringComparison.Ordinal);
        Assert.Equal(text, session.RestoreText(safe));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(json)).GetProperty("text").GetString());
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.NotEmpty(session.CacheInput(json).Hash);
    }

    [Theory]
    [InlineData("4532-0151-1283-0366-4532 0151 1283 0366", "#-#")]
    [InlineData("4532 0151 1283 0366-4532 0151 1283 0366", "#-#")]
    [InlineData("4532015112830366\u00A04532-0151-1283-0366-4532 0151 1283 0366", "#\u00A0#-#")]
    [InlineData("601 234 567\u00A012-<b>", "#\u00A012-<b>")]
    [InlineData("601 234 567\u00A012/28.jan@example.org", "#\u00A012/#")]
    [InlineData("22 123 45 67\u00A012/28.jan@example.org", "#\u00A012/#")]
    [InlineData("601 234 567\u00A0440514 01359-adam.jan123456@example.org", "#\u00A0#-#")]
    [InlineData("440514 01359-adam@example.org", "#-#")]
    [InlineData("440514 01359.jan@example.org", "#.#")]
    [InlineData("440514 01359+jan@example.org", "#+#")]
    [InlineData("440514 01358-adam@example.org", "440514 #")]
    [InlineData("440514 01359-invoice", "#-invoice")]
    public void A_hyphen_can_join_two_complete_identifiers_without_hiding_either(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));

        var masked = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(expected.Count(ch => ch == '#'), masked.TotalMatches);
        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(json).GetProperty("text").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(json)).GetProperty("text").GetString());
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.NotEmpty(session.CacheInput(json).Hash);
    }

    [Theory]
    [InlineData("[44051401458,100,10]")]
    [InlineData("[100,10]")]
    [InlineData("""{"id":44051401458,"items":[100,10]}""")]
    public void The_outer_document_does_not_match_a_dictionary_term_across_nested_JSON_items(string nested)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var input = JsonSerializer.Serialize(new { price = "100,10", nested });
        var safe = session.Protect("doc", input, [new("100,10", "amount")]);

        var data = JsonElement.Parse(safe);
        Assert.StartsWith("[[ZP_", data.GetProperty("price").GetString()!, StringComparison.Ordinal);
        Assert.DoesNotContain("44051401458", safe, StringComparison.Ordinal);
        Assert.Contains("100,10", data.GetProperty("nested").GetString()!, StringComparison.Ordinal);
        _ = JsonElement.Parse(data.GetProperty("nested").GetString()!);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.Equal(nested, JsonElement.Parse(session.RestoreText(safe)).GetProperty("nested").GetString());
    }

    [Theory]
    [InlineData("{\"a\":\"[44051401458]\"}\n{\"b\":1}")]
    [InlineData("{\"a\":44051401458}\r\n{\"b\":5250001090}")]
    [InlineData("{\"a\":44051401458}\n[44051401458]")]
    [InlineData("[44051401458]\r\n{\"a\":\"[44051401458]\"}")]
    [InlineData("[[44051401458]]\n[[44051401458]]")]
    [InlineData("{\"a\":44051401458}\n\n  {\"b\":\"44051401458\"}\n")]
    public void Numbers_in_JSON_lines_are_masked_and_restored_in_their_own_records(string input)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("doc", input);
        var redacted = PiiMasker.Mask(input, PiiMaskOptions.StrictPrivacy).RedactedText;

        Assert.Equal(input, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        foreach (var masked in (string[])[safe, redacted])
        {
            Assert.DoesNotContain("44051401458", masked, StringComparison.Ordinal);
            Assert.DoesNotContain("5250001090", masked, StringComparison.Ordinal);
            foreach (var line in masked.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _ = JsonElement.Parse(line);
        }
    }

    [Fact]
    public void JSON_syntax_in_plain_text_does_not_enable_raw_substitution()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var token = JsonElement.Parse(session.Protect("doc", "[44051401458]"))[0].GetString()!;
        string[] inputs =
        [
            "{\"id\":\"" + token + "\"} and more",
            "{\"id\":\"" + token + "\"}\n42\n{\"end\":1}",
            "{\"id\":\"" + token + "\"}\n{broken}",
        ];
        foreach (var input in inputs)
            Assert.Equal(input.Replace(token, "44051401458", StringComparison.Ordinal), session.RestoreText(input));
    }

    [Theory]
    [InlineData("440 514 013 59", PiiKind.Pesel)]
    [InlineData("440\u00a0514 013 59", PiiKind.Pesel)]
    [InlineData("525 000 109 0", PiiKind.Nip)]
    [InlineData("525\u202F000 109 0", PiiKind.Nip)]
    public void A_valid_identifier_ending_in_a_short_group_does_not_leave_its_suffix(string input, PiiKind kind)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var result = PiiMasker.Mask(input, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(1, result.CountOf(kind));
        Assert.Equal(1, result.TotalMatches);
        var safe = session.Protect("doc", input);
        Assert.Matches(@"^\[\[ZP_[a-z]{20}\]\]$", safe);
        Assert.Equal(input, session.RestoreText(safe));
    }

    [Theory]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366 120", "# #")]
    [InlineData("4532 0151 1283 0366 120 4532 0151 1283 0366", "# #")]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366 120-456-32-19", "# # 120-456-32-19")]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366 120 12/28", "# # 12/28")]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366 609 234 567", "# # 609 234 567")]
    public void The_last_of_two_cards_keeps_the_same_rules_for_adjacent_digits(string input, string expected)
    {
        var result = PiiMasker.Mask(input, new PiiMaskOptions { PaymentCards = true });
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PaymentCardPlaceholder, "#", StringComparison.Ordinal));
        Assert.Equal(2, result.CountOf(PiiKind.PaymentCard));
    }

    [Theory]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366", "# #")]
    [InlineData("4532-0151-1283-0366\u00A04532 0151 1283 0366", "#\u00A0#")]
    [InlineData("4532 0151 1283 0366\u202F4532-0151-1283-0366", "#\u202F#")]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0366 4532 0151 1283 0366", "# # #")]
    [InlineData("4532-0151-1283-0366 4532-0151-1283-0366 12/28", "# # 12/28")]
    [InlineData("4532 0151 1283 0366 4532 0151 1283 0367", "# 4532 0151 1283 0367")]
    [InlineData("4532 0151 1283 0367 4532 0151 1283 0366", "4532 0151 1283 0367 #")]
    [InlineData("4532 0151 1283 0367 4532 0151 1283 0367", "4532 0151 1283 0367 4532 0151 1283 0367")]
    [InlineData("65 4532 0151 1283 0366 4000 8722", "65 4532 0151 1283 0366 4000 8722")]
    [InlineData("PL65 4532 0151 1283 0366 4000 8722", "PL65 4532 0151 1283 0366 4000 8722")]
    public void Adjacent_grouped_cards_are_checked_separately(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        Assert.Equal(expected, result.RedactedText.Replace(PiiMasker.PaymentCardPlaceholder, "#", StringComparison.Ordinal));
        Assert.Equal(expected.Count(ch => ch == '#'), result.CountOf(PiiKind.PaymentCard));
        var safe = session.Protect("doc", text);
        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(json).GetProperty("text").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(json)).GetProperty("text").GetString());
        if (result.HasMatches) Assert.Throws<LlmException>(() => session.CacheInput(text));
    }

    [Theory]
    [InlineData("440514 01359", "#")]
    [InlineData("440514\u00A001359", "#")]
    [InlineData("440514\u202F01359", "#")]
    [InlineData("440514-01359", "#")]
    [InlineData("440514 01355", "440514 01355")]
    [InlineData("601 234 567 440514 01359", "# #")]
    [InlineData("22 123 45 67\u00A0440514 01359", "#\u00A0#")]
    [InlineData("5250001090+48601234567+48602345678", "###")]
    [InlineData("+48601234567+48602345678", "##")]
    [InlineData("601 234 567 1 200,50 zł", "# 1 200,50 zł")]
    [InlineData("22 123 45 67\u00A01 200,50 zł", "#\u00A01 200,50 zł")]
    public void Names_and_numbers_in_adjacent_columns_can_be_masked_together(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var result = PiiMasker.Mask(text, PiiMaskOptions.StrictPrivacy);
        var safe = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));
        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(json).GetProperty("text").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.Equal(expected.Count(ch => ch == '#'), result.TotalMatches);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.NotEmpty(session.CacheInput(json).Hash);
    }

    [Theory]
    [InlineData("żRak", "Rak", false)]
    [InlineData("Rakątek", "Rak", false)]
    [InlineData("Złotówka", "otów", false)]
    [InlineData("Mały", "Mały", true)]
    [InlineData("Adam", "Ada", false)]
    [InlineData("ZłJan", "Jan", false)]
    [InlineData("Zł Jan", "Jan", true)]
    [InlineData("Janędrzej", "Jan", false)]
    public void The_boundaries_of_a_short_term_follow_the_decoded_letters(string name, string term, bool replaced)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        AiPseudonymizationTerm[] terms = [new(term, "person")];
        var input = JsonSerializer.Serialize(new { name });
        var safe = session.Protect("doc", input, terms);
        var plain = session.Protect("doc", name, terms);

        Assert.Equal(replaced, safe.Contains("[[ZP_", StringComparison.Ordinal));
        Assert.Equal(plain, JsonElement.Parse(safe).GetProperty("name").GetString());
        Assert.Equal(name, JsonElement.Parse(session.RestoreText(safe)).GetProperty("name").GetString());
        _ = session.Protect("doc", term, terms);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
    }

    [Theory]
    [InlineData("601 234 567\u00A012")]
    [InlineData("22 123 45 67\u00A012")]
    [InlineData("(22) 123 45 67 5")]
    [InlineData("22 123 45 67 12 kontakt")]
    [InlineData("601 234 567 12")]
    public void A_short_suffix_after_a_grouped_phone_is_not_a_thousands_group(string text)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var phone = text.StartsWith("601", StringComparison.Ordinal) ? "601 234 567" :
            text.StartsWith('(') ? "(22) 123 45 67" : "22 123 45 67";
        var safe = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));

        Assert.Equal("#" + text[phone.Length..], Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(safe, JsonElement.Parse(json).GetProperty("text").GetString());
        Assert.Equal(text, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput(json).Hash);
    }

    [Theory]
    [InlineData("[100,10]", "100,10")]
    [InlineData("""{"items":[100,10]}""", "100,10")]
    [InlineData("[1, 2]", "1, 2")]
    [InlineData("[true,false]", "true,false")]
    [InlineData("""{"items":[123.5,null]}""", "123.5,null")]
    public void A_term_cannot_span_JSON_punctuation_between_independent_scalars(string array, string term)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        AiPseudonymizationTerm[] terms = [new(term, "amount")];
        var input = $$"""{"price":"{{term}}","other":{{array}}}""";

        Assert.Equal(array, session.Protect("doc", array, terms));
        var safe = session.Protect("doc", input, terms);
        Assert.StartsWith("[[ZP_", JsonElement.Parse(safe).GetProperty("price").GetString()!, StringComparison.Ordinal);
        Assert.Equal(array, JsonElement.Parse(safe).GetProperty("other").GetRawText());
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.Equal(input, session.RestoreText(safe));
    }

    [Fact]
    public void The_short_masking_overload_keeps_JSON_well_formed()
    {
        const string input = """{"values":[44051401458,"[PESEL]",[true],[false],null,61109010140000071219812874]}""";
        var safe = PiiMasker.Mask(input);
        var values = JsonElement.Parse(safe).GetProperty("values");

        Assert.Equal(PiiMasker.PeselPlaceholder, values[0].GetString());
        Assert.Equal(PiiMasker.PeselPlaceholder, values[1].GetString());
        Assert.True(values[2][0].GetBoolean());
        Assert.False(values[3][0].GetBoolean());
        Assert.Equal(JsonValueKind.Null, values[4].ValueKind);
        Assert.Equal(PiiMasker.AccountPlaceholder, values[5].GetString());
        Assert.Equal(safe, PiiMasker.Mask(safe));
    }

    [Fact]
    public void A_large_JSON_array_with_no_sensitive_fields_does_not_run_each_number_through_every_masker()
    {
        var input = "[" + string.Join(',', Enumerable.Repeat("123456789.03", 12000)) + "]";
        _ = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(input, result.RedactedText);
        Assert.False(result.HasMatches);
        Assert.True(allocated < 90L * input.Length, $"Allocated {allocated} bytes for {input.Length} characters.");
    }

    [Fact]
    public void A_repeated_scalar_marker_cannot_make_the_restored_document_too_large()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var number = new string('8', 192);
        var safe = session.Protect("doc", "[" + number + "]", [new(number, "id")]);
        var repeated = "[" + string.Join(',', Enumerable.Repeat(safe[1..^1], 2100)) + "]";

        Assert.Throws<LlmException>(() => session.RestoreText(repeated));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public void Nested_JSON_with_a_number_keeps_the_same_depth_limit(int levels)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var text = "[44051401458]";
        for (var i = 0; i < levels; i++) text = JsonSerializer.Serialize(new { value = text });
        if (levels == 9)
        {
            Assert.Throws<LlmException>(() => session.Protect("doc", text));
            return;
        }

        var safe = session.Protect("doc", text);
        Assert.DoesNotContain("44051401458", safe, StringComparison.Ordinal);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        var restored = session.RestoreText(safe);
        for (var i = 0; i < levels; i++)
            restored = JsonElement.Parse(restored).GetProperty("value").GetString()!;
        Assert.Equal("[44051401458]", restored);
    }

    [Theory]
    [InlineData("[44051401458,0]")]
    [InlineData(" [44051401458] ")]
    [InlineData("[[44051401458]]")]
    [InlineData("""{"id":44051401458}""")]
    public void A_JSON_array_held_in_a_string_also_keeps_its_numeric_values(string inner)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var input = JsonSerializer.Serialize(new { inner });
        var safe = session.Protect("doc", input);
        Assert.DoesNotContain("44051401458", safe, StringComparison.Ordinal);

        var nested = JsonElement.Parse(safe).GetProperty("inner").GetString()!;
        Assert.Contains("[[ZP_", nested, StringComparison.Ordinal);
        Assert.Equal(JsonElement.Parse(inner).ValueKind, JsonElement.Parse(nested).ValueKind);
        Assert.Equal(inner, JsonElement.Parse(session.RestoreText(safe)).GetProperty("inner").GetString());
        var masked = PiiMasker.Mask(input, PiiMaskOptions.StrictPrivacy);
        var redacted = JsonElement.Parse(masked.RedactedText).GetProperty("inner").GetString()!;
        Assert.DoesNotContain("44051401458", redacted, StringComparison.Ordinal);
        Assert.Equal(JsonElement.Parse(inner).ValueKind, JsonElement.Parse(redacted).ValueKind);
        Assert.NotEmpty(session.CacheInput(safe).Hash);
    }

    [Theory]
    [InlineData("tel. 601 234 567 12", "tel. # 12")]
    [InlineData("Tel: 22 123 45 67\u00A012", "Tel: #\u00A012")]
    [InlineData("Nr telefonu 601 234 567 15", "Nr telefonu # 15")]
    [InlineData("fax: (22) 123 45 67 15", "fax: # 15")]
    [InlineData("Faks 22 123 45 67 55", "Faks # 55")]
    [InlineData("kod 601 234 567 89", "kod 601 234 567 89")]
    [InlineData("Obrót 601 234 567 890,00 zł", "Obrót 601 234 567 890,00 zł")]
    public void A_labeled_phone_before_a_short_number_has_the_same_boundaries_in_JSON(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("doc", text);
        var json = session.Protect("doc", JsonSerializer.Serialize(new { text }));

        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(json).GetProperty("text").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(json)).GetProperty("text").GetString());
    }

    [Fact]
    public void The_cache_distinguishes_a_number_from_text_and_preserves_a_repeated_number()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var numeric = session.Protect("doc", """{"v":44051401458}""");
        var quoted = session.Protect("doc", """{"v":"44051401458"}""");
        var array = session.Protect("doc", "[ 44051401458,44051401458 ]");

        Assert.NotEqual(session.CacheInput(numeric).Hash, session.CacheInput(quoted).Hash);
        Assert.Equal("""{"v":44051401458}""", session.RestoreText(numeric));
        Assert.Equal("""{"v":"44051401458"}""", session.RestoreText(quoted));
        var one = JsonElement.Parse(numeric).GetProperty("v").GetString();
        Assert.Equal(one, JsonElement.Parse(array)[0].GetString());
        Assert.Equal(one, JsonElement.Parse(array)[1].GetString());
        Assert.Equal("[ 44051401458,44051401458 ]", session.RestoreText(array));
    }

    [Fact]
    public void A_nested_numeric_identifier_round_trips_with_non_ascii_text_and_escaped_keys()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string inner = """ { "zażółć": "🌳", "ni\u0070" : 5250001090, "letter": "ą" } """;
        var outer = JsonSerializer.Serialize(new { note = inner, code = 123 });
        var safe = session.Protect("doc", outer);

        Assert.DoesNotContain("5250001090", safe, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.String, JsonElement.Parse(JsonElement.Parse(safe).GetProperty("note").GetString()!).GetProperty("nip").ValueKind);
        Assert.Equal(inner, JsonElement.Parse(session.RestoreText(safe)).GetProperty("note").GetString());
        Assert.NotEmpty(session.CacheInput(safe).Hash);
    }

    [Fact]
    public void A_number_marker_does_not_change_the_type_of_a_key_or_part_of_a_string()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var safe = session.Protect("doc", "[44051401458]");
        var marker = JsonElement.Parse(safe)[0].GetString()!;
        var reply = $$"""{"{{marker}}":"ref {{marker}}","values":[{"v":"{{marker}}"}]}""";
        var restored = JsonElement.Parse(session.RestoreText(reply));

        Assert.Equal("ref 44051401458", restored.GetProperty("44051401458").GetString());
        Assert.Equal(44051401458L, restored.GetProperty("values")[0].GetProperty("v").GetInt64());
    }

    [Fact]
    public void A_dictionary_value_inside_a_JSON_decimal_masks_the_entire_number()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """[ -1254789.170000, 199, 99.12345e-7 ]""";
        var safe = session.Protect("doc", input, [new("1254789", "amount"), new("12345", "amount")]);

        var data = JsonElement.Parse(safe);
        Assert.Equal(JsonValueKind.String, data[0].ValueKind);
        Assert.Equal(JsonValueKind.Number, data[1].ValueKind);
        Assert.Equal(JsonValueKind.String, data[2].ValueKind);
        Assert.DoesNotContain("170000", safe, StringComparison.Ordinal);
        Assert.Equal(input, session.RestoreText(safe));
    }

    [Theory]
    [InlineData("44051401458")]
    [InlineData("4532015112830366")]
    [InlineData("5250001090")]
    public void A_numeric_and_a_quoted_identifier_in_JSON_keep_their_types(string number)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var source = $$"""{"city":"Łódź","data":[{{number}},"{{number}}"],"other":17}""";

        var hidden = session.Protect("doc", source);

        Assert.DoesNotContain(number, hidden, StringComparison.Ordinal);
        var body = JsonElement.Parse(hidden);
        var first = body.GetProperty("data")[0].GetString()!;
        var second = body.GetProperty("data")[1].GetString()!;
        Assert.StartsWith("[[ZP_", first, StringComparison.Ordinal);
        Assert.StartsWith("[[ZP_", second, StringComparison.Ordinal);
        Assert.NotEmpty(session.CacheInput(hidden).Hash);
        Assert.Equal(17, body.GetProperty("other").GetInt32());
        Assert.Equal(number, session.RestoreText(first));
        Assert.Equal(number, session.RestoreText(second));
        Assert.Equal(source, session.RestoreText(hidden));
        Assert.Equal(JsonValueKind.Number, JsonElement.Parse(session.RestoreText(hidden)).GetProperty("data")[0].ValueKind);
    }

    [Theory]
    [InlineData("44051401458")]
    [InlineData("4532015112830366")]
    [InlineData("5250001090")]
    public void A_redacted_numeric_identifier_is_a_string_inside_JSON(string number)
    {
        var source = $$"""{"city":"Łódź","data":[{{number}},"{{number}}"],"other":17}""";

        var result = PiiMasker.Mask(source, PiiMaskOptions.StrictPrivacy);

        Assert.DoesNotContain(number, result.RedactedText, StringComparison.Ordinal);
        Assert.Equal(2, result.TotalMatches);
        var body = JsonElement.Parse(result.RedactedText);
        var items = body.GetProperty("data");
        Assert.Equal(JsonValueKind.String, items[0].ValueKind);
        Assert.Equal(items[0].GetString(), items[1].GetString());
        Assert.Equal(17, body.GetProperty("other").GetInt32());
        Assert.False(PiiMasker.Audit(result.RedactedText).HasMatches);
    }

    [Theory]
    [InlineData("601 234 567\u00A0890,00 PLN")]
    [InlineData("601 234 567\u202F890 kg")]
    [InlineData("123 456 789\u00A0000")]
    [InlineData("1\u00A0601 234 567,00 zł")]
    [InlineData("1 601 234 567\u00A0PLN")]
    [InlineData("601 234 567\u00A0890 123")]
    public void A_JSON_space_between_groups_of_a_large_amount_does_not_create_a_phone(string amount)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var source = JsonSerializer.Serialize(new { amount });
        Assert.Equal(amount, session.Protect("amount", amount));
        Assert.Equal(source, session.Protect("amount", source));
        Assert.Equal(source, PiiMasker.Mask(source, PiiMaskOptions.PersonalData).RedactedText);
        Assert.NotEmpty(session.CacheInput(source).Hash);
    }

    [Theory]
    [InlineData("-1245")]
    [InlineData("1.234e+10")]
    [InlineData("480.50")]
    [InlineData("true")]
    [InlineData("null")]
    public void A_dictionary_value_can_be_a_JSON_scalar_without_corrupting_the_document(string scalar)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var source = $$"""{"data":[{{scalar}},"{{scalar}}"],"city":"Łódź"}""";
        var safe = session.Protect("doc", source, [new(scalar, "entry")]);

        Assert.DoesNotContain(scalar, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.String, JsonElement.Parse(safe).GetProperty("data")[0].ValueKind);
        Assert.Equal(source, session.RestoreText(safe));
    }

    [Theory]
    [InlineData("ul. Polna 12 (22) 123-45-67 602 345 678", "ul. Polna 12 # #")]
    [InlineData("pok. 5 (022) 123-45-67 602 345 678", "pok. 5 # #")]
    [InlineData("ul. Polna 12 601-234-567 602 345 678", "ul. Polna 12 # #")]
    [InlineData("lokal 17 22-123-45-67 602 345 678", "lokal 17 # #")]
    [InlineData("00-950 (22) 123-45-67 602 345 678", "00-950 # #")]
    [InlineData("pok. 5\u00A0(022)123 45 67 22 234 56 78", "pok. 5\u00A0# #")]
    [InlineData("Saldo 12 601 234 567 602 345 678 PLN", "Saldo 12 601 234 567 602 345 678 PLN")]
    [InlineData("Ref. 123-456-789PL", "Ref. 123-456-789PL")]
    [InlineData("Ref.: 22-123-45-67A1", "Ref.: 22-123-45-67A1")]
    [InlineData("123-456-789PL", "#PL")]
    [InlineData("22-123-45-67PL", "#PL")]
    [InlineData("(22) 123-45-67 602 345 678", "# #")]
    [InlineData("(022) 123-45-67 602 345 678", "# #")]
    [InlineData("(22) 123-45-67 22 234 56 78", "# #")]
    [InlineData("(22) 123 45 67 601 234 567", "# #")]
    [InlineData("601 234 567 (022)123 45 67", "# #")]
    [InlineData("22 123 45 67 (22) 123 45 67 602 345 678", "# # #")]
    [InlineData("Kod 123-456-789A", "Kod 123-456-789A")]
    [InlineData("Kod 123-456-789PL", "Kod 123-456-789PL")]
    [InlineData("Kod 22-123-45-67A", "Kod 22-123-45-67A")]
    [InlineData("Kod: 22-123-45-67A1", "Kod: 22-123-45-67A1")]
    [InlineData("SKU 123-456-789PL", "SKU 123-456-789PL")]
    [InlineData("Tel. 601-234-567PL", "Tel. #PL")]
    [InlineData("Tel. 601 234 567 2026-12-25T14:30", "Tel. # 2026-12-25T14:30")]
    [InlineData("Tel. 22 123 45 67 2026-12-25T14:30:57Z", "Tel. # 2026-12-25T14:30:57Z")]
    [InlineData("601 234 567 602 345 678 2026-12-25T14:30:57+01:00", "# # 2026-12-25T14:30:57+01:00")]
    [InlineData("Tel. 601 234 567 2026-12-25T", "Tel. 601 234 567 2026-12-25T")]
    [InlineData("601 234 567 602 345 678", "# #")]
    [InlineData("601 234 567\u00a0602 345 678", "#\u00a0#")]
    [InlineData("22 123 45 67 22 123 45 67", "# #")]
    [InlineData("22 123 45 67\u00a022 123 45 67", "#\u00a0#")]
    [InlineData("22 123 45 67 601 234 567", "# #")]
    [InlineData("601 234 567 22 123 45 67", "# #")]
    [InlineData("601 234 567 22-123-45-67", "# #")]
    [InlineData("601 234 567 602 345 678 603 456 789", "# # #")]
    [InlineData("Tel. 601 234 567 2026-12-25", "Tel. # 2026-12-25")]
    [InlineData("Tel. 601 234 567 12/28", "Tel. # 12/28")]
    [InlineData("Tel. 22 123 45 67 12.02.2026", "Tel. # 12.02.2026")]
    [InlineData("Saldo 12 601 234 567 zł", "Saldo 12 601 234 567 zł")]
    [InlineData("Saldo 601 234 567 602 345 678 zł", "Saldo 601 234 567 602 345 678 zł")]
    [InlineData("Obrót 601 234 567 602 345 678 910", "Obrót 601 234 567 602 345 678 910")]
    [InlineData("Saldo 601 234 567 890,00 EUR", "Saldo 601 234 567 890,00 EUR")]
    [InlineData("Seria 123-456-789-123-456-789", "Seria 123-456-789-123-456-789")]
    [InlineData("Numer 601-234-567-05/1234", "Numer 601-234-567-05/1234")]
    [InlineData("Numer 601-234-567-01/28-03", "Numer 601-234-567-01/28-03")]
    [InlineData("Numer 601-234-567-01/28/03", "Numer 601-234-567-01/28/03")]
    [InlineData("601 234 567złotych", "601 234 567złotych")]
    [InlineData("601 234 567PLNbrutto", "601 234 567PLNbrutto")]
    [InlineData("Stan 125 000 500szt.", "Stan 125 000 500szt.")]
    [InlineData("22 123 45 67PLN", "22 123 45 67PLN")]
    [InlineData("Kod 00123456789PL", "Kod 00123456789PL")]
    [InlineData("Kod 001-234-567-890A", "Kod 001-234-567-890A")]
    [InlineData("601 234 567tel602 345 678", "#tel#")]
    [InlineData("601 234 567fax22 123 45 67", "#fax#")]
    [InlineData("22 123 45 67tel601 234 567", "#tel#")]
    [InlineData("TELEFON601 234 567", "TELEFON#")]
    [InlineData("GSM601-234-567", "GSM#")]
    [InlineData("hotel601 234 567", "hotel601 234 567")]
    [InlineData("NR(22) 123 45 67-12/28", "NR#-12/28")]
    [InlineData("tel+48 601 234 567", "tel#")]
    [InlineData("22 123 45 67-123", "22 123 45 67-123")]
    public void Adjacent_grouped_phones_do_not_hide_each_other(string text, string expected) =>
        CheckProtectedPhones(text, expected);

    private static void CheckProtectedPhones(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var masked = PiiMasker.Mask(text, PiiMaskOptions.PersonalData);
        var safe = session.Protect("contact", text);

        Assert.Equal(expected, masked.RedactedText.Replace(PiiMasker.PhonePlaceholder, "#", StringComparison.Ordinal));
        Assert.Equal(expected.Count(ch => ch == '#'), PiiMasker.Audit(text, PiiMaskOptions.PersonalData).TotalMatches);
        if (expected.Contains('#'))
        {
            Assert.Throws<LlmException>(() => session.CacheInput(text));
            Assert.Throws<LlmException>(() => session.CacheInput(JsonSerializer.Serialize(new { value = text })));
        }
        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        var json = JsonSerializer.Serialize(new { value = text });
        var protectedJson = session.Protect("contact", json);
        Assert.NotEmpty(session.CacheInput(protectedJson).Hash);
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(protectedJson).GetProperty("value").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(protectedJson)).GetProperty("value").GetString());
    }

    [Theory]
    [InlineData("601 234 567: 601 234 567-12/28", "#: #-12/28")]
    [InlineData("601 234 567-12/28", "#-12/28")]
    [InlineData("601 234 567nr", "#nr")]
    [InlineData("Tel. 601 234 567nr sprawy", "Tel. #nr sprawy")]
    [InlineData("Tel. 601-234-567wew. 54", "Tel. #wew. 54")]
    [InlineData("Tel. +48 601 234 567nr 8", "Tel. #nr 8")]
    [InlineData("Tel. (22) 123-45-67wew. 55", "Tel. #wew. 55")]
    [InlineData("Tel. 601 234 567kontakt", "Tel. #kontakt")]
    [InlineData("601 234 567Jan", "#Jan")]
    [InlineData("nr601 234 567", "nr#")]
    [InlineData("tel601-234-567", "tel#")]
    [InlineData("601 234 567zł", "601 234 567zł")]
    [InlineData("601 234 567PLN", "601 234 567PLN")]
    [InlineData("601 234 567,00 zł", "601 234 567,00 zł")]
    [InlineData("601 234 567 890", "601 234 567 890")]
    [InlineData("601 234 567-123", "601 234 567-123")]
    [InlineData("601 234 567-12/2026", "#-12/2026")]
    [InlineData("Tel. +48601234567nr", "Tel. #nr")]
    [InlineData("Tel. 0048 601 234 567kontakt", "Tel. #kontakt")]
    [InlineData("Tel. +48 (22) 123-45-67biuro", "Tel. #biuro")]
    [InlineData("Tel. 601 234 567zadzwoń", "Tel. #zadzwoń")]
    [InlineData("Tel. 601-234-567-12/28", "Tel. #-12/28")]
    [InlineData("Tel. 601 234 567-01/27", "Tel. #-01/27")]
    [InlineData("Numer 601 234 567-23/28", "Numer 601 234 567-23/28")]
    [InlineData("Obrót 601 234 567 EUR", "Obrót 601 234 567 EUR")]
    [InlineData("Stan 100 000 000szt.", "Stan 100 000 000szt.")]
    [InlineData("Kod ABC601234567X", "Kod ABC601234567X")]
    [InlineData("Numer 601-234-567-822", "Numer 601-234-567-822")]
    [InlineData("601 234 567,89 PLN", "601 234 567,89 PLN")]
    [InlineData("PLN601 234 567", "PLN601 234 567")]
    [InlineData("2026-12-25", "2026-12-25")]
    [InlineData("Tel. 601\u00A0234\u00A0567nr", "Tel. #nr")]
    [InlineData("601 234 567\u00a0zł", "601 234 567\u00a0zł")]
    [InlineData("601 234 567\u202fPLN", "601 234 567\u202fPLN")]
    [InlineData("601 234 567\tPLN", "601 234 567\tPLN")]
    [InlineData("Tel. (22) 123-45-67 zł", "Tel. # zł")]
    public void Grouped_phones_next_to_a_word_or_month_are_kept_separate(string text, string expected)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("contact", text);

        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.Equal(expected, Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, session.RestoreText(safe));
        var json = JsonSerializer.Serialize(new { value = text });
        var protectedJson = session.Protect("contact", json);
        Assert.NotEmpty(session.CacheInput(protectedJson).Hash);
        Assert.Equal(expected, Regex.Replace(JsonElement.Parse(protectedJson).GetProperty("value").GetString()!, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(text, JsonElement.Parse(session.RestoreText(protectedJson)).GetProperty("value").GetString());
        if (expected.Contains('#'))
        {
            Assert.True(PiiMasker.Audit(text, PiiMaskOptions.PersonalData).HasMatches);
            Assert.Throws<LlmException>(() => session.CacheInput(text));
        }
    }

    [Theory]
    [InlineData("18,50 PLN")]
    [InlineData("18:30")]
    [InlineData("609 234 567")]
    public void Masking_just_the_card_preserves_the_following_amount_time_or_phone(string following)
    {
        foreach (var checksums in new[] { true, false })
        {
            var options = new PiiMaskOptions { PaymentCards = true, ValidateChecksums = checksums };
            var result = PiiMasker.Mask("4532 0151 1283 0366 " + following, options);
            Assert.Equal(PiiMasker.PaymentCardPlaceholder + " " + following, result.RedactedText);
            Assert.Equal(1, result.TotalMatches);
        }
    }

    [Theory]
    [InlineData("Anna Maria Kowalska", "Anna Maria", "Maria Kowalska")]
    [InlineData("Anna Nowak-Kowalska", "Anna Nowak", "Nowak-Kowalska")]
    [InlineData("Anna Maria Kowalska z Gdyni", "Anna Maria", "Maria Kowalska", "Kowalska z Gdyni")]
    [InlineData("ABABABA", "ABABA")]
    public void Overlapping_dictionary_values_cover_the_whole_phrase(string input, params string[] terms)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var marker = session.Protect("name", input, [.. terms.Select(term => new AiPseudonymizationTerm(term, "person"))]);

        Assert.Equal("#", Regex.Replace(marker, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal(new Dictionary<string, int> { ["term"] = 1 }, session.Counts);
        Assert.NotEmpty(session.CacheInput(marker).Hash);
        Assert.Equal(input, session.RestoreText(marker));
        var schema = JsonSerializer.SerializeToElement(new { type = "string" });
        var field = JsonSerializer.SerializeToElement(marker);
        Assert.Throws<LlmException>(() => session.RestoreJson(field, schema, new Dictionary<string, AiPseudonymizationField> { [""] = new("name", "person") }));
        var restored = session.RestoreJson(field, schema, new Dictionary<string, AiPseudonymizationField> { [""] = new("name", "term") });
        Assert.Equal(input, restored.GetString());
    }

    [Theory]
    [InlineData("Adam Nowak", "Ada")]
    [InlineData(@"C:\braki\raport.pdf", "Rak")]
    [InlineData("""{"path":"C:\\braki\\raport.pdf"}""", "Rak")]
    [InlineData("""{"path":"C:\\fala"}""", "Ala")]
    public void A_separate_short_name_does_not_match_another_name_or_path(string input, string term)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        AiPseudonymizationTerm[] terms = [new(term, "person")];
        _ = session.Protect("name", term, terms);

        Assert.Equal(input, session.Protect("description", input, terms));
        Assert.NotEmpty(session.CacheInput(input).Hash);
    }

    [Theory]
    [InlineData("""{"name":"\nRak"}""")]
    [InlineData("""{"name":"\u0052ak"}""")]
    [InlineData("""{"raw":"{\"name\":\"\\u0052ak\"}"}""")]
    public void A_previously_protected_name_is_checked_in_decoded_JSON(string input)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        _ = session.Protect("name", "Rak", [new("Rak", "person")]);

        Assert.Throws<LlmException>(() => session.CacheInput(input));
    }

    [Theory]
    [InlineData("Biuro \"Alfa\"")]
    [InlineData("Kraków\nPolna 2")]
    [InlineData(@"C:\temp")]
    public void Restored_JSON_quotes_the_value_but_a_standalone_marker_returns_the_original_text(string name)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var text = JsonSerializer.Serialize(new { contact = name });

        var result = session.Protect("field", text, [new(name, "company")]);
        var marker = JsonElement.Parse(result).GetProperty("contact").GetString()!;
        Assert.Equal(name, session.RestoreText(marker));
        Assert.Equal(name, JsonElement.Parse(session.RestoreText(result)).GetProperty("contact").GetString());
        var nested = JsonSerializer.Serialize(new { raw = result });
        var restored = JsonElement.Parse(session.RestoreText(nested)).GetProperty("raw").GetString()!;
        Assert.Equal(name, JsonElement.Parse(restored).GetProperty("contact").GetString());
    }

    [Fact]
    public void A_quoted_title_and_a_path_do_not_absorb_the_start_of_a_JSON_array()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """Temat "faktura" w C:\nowy ["jan\u0040kowalski.pl"]""";

        var safe = session.Protect("field", input);
        Assert.Equal("""Temat "faktura" w C:\nowy ["#"]""", Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.Equal("""Temat "faktura" w C:\nowy ["jan@kowalski.pl"]""", session.RestoreText(safe));
    }

    [Theory]
    [InlineData("""["end ", " \u0052ak"]""")]
    [InlineData("""{"name ": " \u0052ak"}""")]
    [InlineData("""["end ", {"name": " \u0052ak"}]""")]
    public void Spaces_at_the_edges_of_adjacent_JSON_strings_do_not_hide_the_second_value(string text)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("field", text, [new("Rak", "person")]);

        Assert.Equal(1, session.Counts.GetValueOrDefault("person"));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(text), JsonElement.Parse(session.RestoreText(safe))));
    }

    [Theory]
    [InlineData("\"Alfa\"")]
    [InlineData("""{"contact":"\"Alfa\""}""")]
    public void Quotes_can_belong_to_a_registered_name(string input)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("field", input, [new("\"Alfa\"", "company")]);

        Assert.Equal(1, session.Counts.GetValueOrDefault("company"));
        Assert.DoesNotContain("Alfa", safe, StringComparison.Ordinal);
        Assert.Equal(input, session.RestoreText(safe));
    }

    [Fact]
    public void Quoted_plain_text_and_a_serialized_string_share_a_value_but_keep_their_own_escaping()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string path = @"C:\Units\Jan";
        var plain = '"' + path + '"';
        AiPseudonymizationTerm[] terms = [new(path, "path")];

        var quoted = session.Protect("field", plain, terms);
        var literal = session.Protect("field", JsonSerializer.Serialize(path), terms);
        var embedded = session.Protect("field", JsonSerializer.Serialize(new { cmd = plain }), terms);

        Assert.Equal(plain, session.RestoreText(quoted));
        Assert.Equal(path, JsonElement.Parse(session.RestoreText(literal)).GetString());
        Assert.Equal(plain, JsonElement.Parse(session.RestoreText(embedded)).GetProperty("cmd").GetString());
    }

    [Theory]
    [InlineData("""{"a":"x\ny"} C:\temp <jan@example.com> "ok" """)]
    [InlineData("""Subject "invoice", C:\braki\raport.pdf "end" """)]
    public void A_complete_quotation_is_not_paired_again_with_the_next_one(string text)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("field", text, [new("Rak", "person")]);

        Assert.Equal(0, session.Counts.GetValueOrDefault("person"));
        Assert.Equal(text, session.RestoreText(safe));
    }

    [Theory]
    [InlineData("""["x "] " \u0052ak" """)]
    [InlineData("{\"a\":\"x \"}\n\" \\u0052ak\"")]
    [InlineData("""5" ["\u0052ak"]""")]
    public void A_literal_after_a_container_or_an_inch_mark_is_still_decoded(string text)
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();

        var safe = session.Protect("field", text, [new("Rak", "person")]);

        Assert.Equal(1, session.Counts.GetValueOrDefault("person"));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.Throws<LlmException>(() => session.CacheInput(text));
    }

    [Fact]
    public void Serializing_an_already_quoted_path_adds_only_one_layer_of_escapes()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string path = @"C:\Units\Jan";
        var plain = '"' + path + '"';
        var input = JsonSerializer.Serialize(plain);

        var safe = session.Protect("field", input, [new(path, "path")]);

        Assert.Equal(plain, JsonElement.Parse(session.RestoreText(safe)).GetString());
    }

    [Fact]
    public void A_quoted_name_does_not_match_an_unquoted_value_between_JSON_delimiters()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """{"contact":"\"Alfa\"","note":"Alfa"}""";

        var safe = session.Protect("field", input, [new("\"Alfa\"", "company")]);

        Assert.Equal("Alfa", JsonElement.Parse(safe).GetProperty("note").GetString());
        Assert.NotEmpty(session.CacheInput(safe).Hash);
        Assert.Throws<LlmException>(() => session.CacheInput(input));
        Assert.Equal(input, session.RestoreText(safe));
    }

    [Fact]
    public void A_path_after_an_inch_mark_does_not_hide_the_next_JSON_string()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """Monitor 27" C:\nowy ["jan\u0040example.com"]""";

        var safe = session.Protect("field", input);

        Assert.Equal("""Monitor 27" C:\nowy ["#"]""", Regex.Replace(safe, @"\[\[ZP_[a-z]{20}\]\]", "#"));
        Assert.NotEmpty(session.CacheInput(safe).Hash);
    }

    [Fact]
    public void Quotes_in_prose_do_not_turn_a_Windows_path_into_a_JSON_string()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """Subject "invoice" from <jan@example.com> in C:\temp "end" """;

        var safe = session.Protect("field", input);

        Assert.Equal(input, session.RestoreText(safe));
    }

    [Fact]
    public void A_JSON_string_embedded_in_a_field_keeps_its_own_escapes()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string company = "Firma \"Alfa\"";
        var text = JsonSerializer.Serialize(new { raw = JsonSerializer.Serialize(company) });

        var safe = session.Protect("field", text, [new(company, "company")]);

        var raw = JsonElement.Parse(session.RestoreText(safe)).GetProperty("raw").GetString()!;
        Assert.Equal(company, JsonElement.Parse(raw).GetString());
    }

    [Fact]
    public void Escapes_in_a_leaf_are_not_an_extra_level_of_nested_JSON()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var text = """{"name":"\u0052ak","notes":"a\nb"}""";
        for (var i = 0; i < 8; i++) text = JsonSerializer.Serialize(new { raw = text });

        var safe = session.Protect("field", text, [new("Rak", "person")]);

        Assert.NotEmpty(session.CacheInput(safe).Hash);
        var restored = session.RestoreText(safe);
        for (var i = 0; i < 8; i++) restored = JsonElement.Parse(restored).GetProperty("raw").GetString()!;
        Assert.Equal("Rak", JsonElement.Parse(restored).GetProperty("name").GetString());
        Assert.Equal("a\nb", JsonElement.Parse(restored).GetProperty("notes").GetString());
    }

    [Fact]
    public void Marker_expansion_is_checked_before_returning_an_unusable_result()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var text = string.Join(" ", Enumerable.Repeat("Jan", 15_000));

        Assert.Throws<LlmException>(() => session.Protect("field", text, [new("Jan", "person")]));
    }

    [Fact]
    public void Literal_angle_brackets_in_JSON_do_not_exhaust_the_restoration_limit()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        var text = "{\"note\":\"" + new string('<', 65_000) + " jan@example.com\"}";

        var safe = session.Protect("field", text);

        Assert.Equal(text, session.RestoreText(safe));
    }

    [Fact]
    public void A_quoted_fragment_in_a_field_keeps_its_literal_less_than_sign()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """{"msg":"Wpisał \"<b>\\nJan\""}""";

        var safe = session.Protect("field", input, [new("Jan", "person")]);

        Assert.DoesNotContain("Jan", safe, StringComparison.Ordinal);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(input), JsonElement.Parse(session.RestoreText(safe))));
    }

    [Fact]
    public void Eight_levels_of_JSON_inside_JSON_round_trip_but_the_ninth_is_refused()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        AiPseudonymizationTerm[] terms = [new("Rak", "person")];
        var text = """{"name":"Rak"}""";
        for (var i = 0; i < 8; i++) text = JsonSerializer.Serialize(new { raw = text });

        var safe = session.Protect("field", text, terms);

        Assert.NotEmpty(session.CacheInput(safe).Hash);
        var restored = session.RestoreText(safe);
        for (var i = 0; i < 8; i++) restored = JsonElement.Parse(restored).GetProperty("raw").GetString()!;
        Assert.Equal("Rak", JsonElement.Parse(restored).GetProperty("name").GetString());
        Assert.Throws<LlmException>(() => session.Protect("field", JsonSerializer.Serialize(new { raw = text }), terms));
    }

    [Fact]
    public void Dictionary_values_cannot_consume_the_quote_that_ends_a_JSON_string()
    {
        using var origin = new AiAuditContext("test-company", "test-user", "test-case").Use();
        using var session = new AiPseudonymizationSession();
        const string input = """{"name":"Alfa"}""";

        var safe = session.Protect("field", input, [new("Alfa\"", "company")]);
        Assert.Equal(input, safe);
    }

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
    [InlineData("Jan Nowak <jan@firma.pl>", "# <#>", "Jan Nowak")]
    [InlineData("Jan Nowak <jan@firma.pl>", "#", "Jan Nowak", "Nowak <jan@firma.pl>")]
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
    [Theory]
    [InlineData(24_000)] // 304 KiB
    [InlineData(48_000)] // 609 KiB
    [InlineData(161_320)] // 2 MiB
    public void Phone_numbers_at_the_end_of_a_large_JSON_array_are_masked(int count)
    {
        var amounts = string.Concat(Enumerable.Repeat("123456789.03,", count));
        var input = "[" + amounts + "\"tel. 601234567, 601 234 567, (22) 123-45-67\"]";
        var start = Stopwatch.GetTimestamp();
        var result = PiiMasker.Mask(input, PiiMaskOptions.PersonalData);
        TestContext.Current.TestOutputHelper?.WriteLine($"{input.Length} characters in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");

        Assert.Equal(3, result.TotalMatches);
        Assert.Equal(3, result.CountOf(PiiKind.Phone));
        var phone = PiiMasker.PhonePlaceholder;
        Assert.Equal($"[{amounts}\"tel. {phone}, {phone}, {phone}\"]", result.RedactedText);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("123 456 789,03; ")]
    public void A_phone_and_an_email_address_after_a_long_run_of_digits_are_masked(string row)
    {
        var numbers = row.Length == 1 ? new string(row[0], 2_097_152) : string.Concat(Enumerable.Repeat(row, 2_097_152 / row.Length));
        var result = PiiMasker.Mask(numbers + " tel. 601234567 12,50 biuro@example.org", PiiMaskOptions.PersonalData);

        Assert.Equal(2, result.TotalMatches);
        Assert.Equal($"{numbers} tel. {PiiMasker.PhonePlaceholder} 12,50 [email]", result.RedactedText);
    }

    [Fact]
    public void Rejecting_a_series_does_not_rescan_every_suffix()
    {
        const string number = "601-234-567 ";
        LinearTime.Check("numbers before a currency", 1600,
            n => string.Concat(Enumerable.Repeat(number, n)) + "PLN",
            text =>
            {
                var result = PiiMasker.Mask(text, PiiMaskOptions.PersonalData);
                Assert.Equal(text.Length / number.Length - 1, result.CountOf(PiiKind.Phone));
                Assert.EndsWith($"{PiiMasker.PhonePlaceholder} 601-234-567 PLN", result.RedactedText, StringComparison.Ordinal);
            });
    }

    /// <summary>A name that is not a key ("x-passwd=") must not cost a search through the thousands of characters after it.</summary>
    [Theory]
    [InlineData("x-passwd=\\\"")]
    [InlineData("x-passwd=")]
    public void Time_with_many_names_that_are_not_keys_grows_with_the_length(string name) =>
        LinearTime.Check(name, 8_000, length => string.Concat(Enumerable.Repeat(name, length / name.Length)),
            text => Assert.False(PiiMasker.Audit(text, PiiMaskOptions.Secrets).HasMatches));
}

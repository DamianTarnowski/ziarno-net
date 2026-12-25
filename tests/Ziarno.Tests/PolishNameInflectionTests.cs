using Ziarno.Polish;

namespace Ziarno.Tests;

/// <summary>Inflected names, companies, and complete identifiers in Polish text.</summary>
public sealed class PolishNameInflectionTests
{
    [Theory]
    [InlineData("Urząd Skarbowy", "Wezwanie z Urzędu Skarbowego", true)]
    [InlineData("Urząd Zamówień Publicznych", "wyrok Prezesa Urzędu Zamówień Publicznych", true)]
    [InlineData("Tartak Dąb", "faktura z Tartaku Dębu", true)]
    [InlineData("Dąb Bomex", "umowa z Dębem Bomexem", true)]
    [InlineData("Urząd Skarbowy", "Urząd Miasta", false)]
    public void Names_with_a_nasal_vowel_are_recognized_in_inflected_forms(string name, string text, bool expected) =>
        Assert.Equal(expected, new PolishEntityMentions(text).HasName(name));

    [Theory]
    [InlineData("anna@szkola.pl", "Kontakt: anna@szkola.pl.", true)]
    [InlineData("anna@szkola.pl", "Kontakt: <anna@szkola.pl>, tel. 22", true)]
    [InlineData("anna@szkola.pl", "joanna@szkola.pl i anna@szkola.pl", true)]
    [InlineData("anna@szkola.pl", "Kontakt: joanna@szkola.pl", false)]
    [InlineData("anna@szkola.pl", "Kontakt: j.anna@szkola.pl", false)]
    [InlineData("anna@szkola.pl", "Kontakt: anna@szkola.pl.evil.com", false)]
    [InlineData("anna@szkola.pl", "Kontakt: anna@szkola.plus", false)]
    public void Email_requires_a_full_match(string key, string text, bool expected) =>
        Assert.Equal(expected, new PolishEntityMentions(text).HasEmail(key));

    [Theory]
    [InlineData("Olka Kowalskiego", "Olek Kowalski", true)]
    [InlineData("u Irka", "Irek", true)]
    [InlineData("do Ełku", "Ełk", true)]
    [InlineData("Olka", "Olga", false)]
    [InlineData("Nowy", "Nowak", false)]
    [InlineData("Kasa", "Kasia", false)]
    public void A_short_name_with_a_fleeting_vowel_survives_the_database_filter(string query, string name, bool expected)
    {
        var terms = PolishNames.Terms(query);
        Assert.Equal(expected, PolishNames.Matches(name, terms));
        if (expected)
        {
            Assert.Contains(PolishNames.Prefilter(terms)!, PolishNames.Fold(name), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Olek Kowalski", "rozmowa z Olkiem Kowalskim")]
    [InlineData("Ogień", "bez ognia")]
    [InlineData("Tartak Dąb", "faktura z Tartaku Dębu")]
    [InlineData("Urząd Skarbowy", "Wezwanie z Urzędu Skarbowego")]
    public void Name_prefixes_are_also_text_prefixes(string name, string text)
    {
        Assert.True(new PolishEntityMentions(text).HasName(name));
        var prefixes = PolishEntityNames.TextPrefixes(text);
        Assert.All(PolishEntityNames.NamePrefixes(name), p => Assert.Contains(p, prefixes));
    }

    [Theory]
    [InlineData("PGE S.A.", "PGI sp. z o.o.", false)]
    [InlineData("PGE SA", "PGI", false)]
    [InlineData("PZU SPÓŁKA AKCYJNA", "PZA", false)]
    [InlineData("PGE S.A.", "PGE Polska Grupa Energetyczna", true)]
    [InlineData("DLA OLI", "Ola", true)]
    [InlineData("DLA JANA NOWAKA", "Jan Nowak", true)]
    [InlineData("KWIATY OLI", "Kwiaty Ola", true)]
    public void A_company_acronym_keeps_its_meaning_before_a_legal_suffix(string query, string name, bool expected) =>
        Assert.Equal(expected, PolishNames.Matches(name, PolishNames.Terms(query)));

    [Theory]
    [InlineData("NIP: 534\u00A0951\u00A082\u00A014")]
    [InlineData("NIP: 534\u2013951\u201382\u201314")]
    [InlineData("1) 534-951-82-14")]
    [InlineData("NIP: 534-951-82-14")]
    public void Tax_identifiers_allow_nonbreaking_spaces_and_en_dashes(string text) =>
        Assert.True(new PolishEntityMentions(text).HasDigits("5349518214"));

    [Theory]
    [InlineData("tel. (22) 123-45-67", "221234567")]
    [InlineData("tel. +48 (22) 123 45 67", "221234567")]
    [InlineData("tel. +48\u00A0512\u00A0384\u00A0907", "512384907")]
    [InlineData("(1) 512 384 907", "512384907")]
    [InlineData("(12) 512 384 907", "512384907")]
    public void A_phone_may_have_a_parenthesized_prefix(string text, string phone) =>
        Assert.True(new PolishEntityMentions(text).HasPhone(phone));
}

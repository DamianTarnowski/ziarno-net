using Ziarno.Polish;

namespace Ziarno.Tests;

public sealed class PolishMentionBoundaryTests
{
    [Theory]
    [InlineData("(12) 534-95-18-214", "125349518", false)]
    [InlineData("(12) 51 234 56 78", "125123456", false)]
    [InlineData("(12) 512 384 907", "125123849", false)]
    [InlineData("(12) 512 384 907", "512384907", true)]
    [InlineData("Tel. (22) 123 45 67, wew. 123", "221234567", true)]
    [InlineData("+48\u00a0(22)\u00a0123-45-67", "221234567", true)]
    public void A_list_number_before_a_longer_identifier_is_not_an_area_code(string text, string phone, bool expected) =>
        Assert.Equal(expected, new PolishEntityMentions(text).HasPhone(phone));

    [Theory]
    [InlineData("_anna@example.org", false)]
    [InlineData("jan__anna@example.org", false)]
    [InlineData("jan+_anna@example.org", false)]
    [InlineData("Anna <anna@example.org>.", true)]
    [InlineData("Adres: anna@example.org.", true)]
    public void A_joined_mailbox_name_must_not_match_a_suffix(string text, bool expected) =>
        Assert.Equal(expected, new PolishEntityMentions(text).HasEmail("anna@example.org"));

    [Theory]
    [InlineData("Joel", "Joli", false)]
    [InlineData("Pies", "Pisa", false)]
    [InlineData("Biel", "Bila", false)]
    [InlineData("Olek", "Olka", true)]
    [InlineData("Irek", "Irka", true)]
    public void A_fleeting_e_needs_consonants_on_both_sides(string name, string query, bool expected)
    {
        var terms = PolishNames.Terms(query);
        Assert.Equal(expected, PolishNames.Matches(name, terms));
        if (expected) Assert.Contains(PolishNames.Prefilter(terms)!, PolishNames.Fold(name), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("O OLI", "Ola", true)]
    [InlineData("Z OLĄ", "Ola", true)]
    [InlineData("O EWIE", "Ewa", true)]
    [InlineData("Z OLKIEM", "Olek", true)]
    [InlineData("PGE S.A.", "PGI sp. z o.o.", false)]
    [InlineData("PGE SP. Z O.O.", "PGI sp. z o.o.", false)]
    public void One_letter_prepositions_do_not_make_a_name_an_acronym(string query, string name, bool expected) =>
        Assert.Equal(expected, PolishNames.Matches(name, PolishNames.Terms(query)));
}

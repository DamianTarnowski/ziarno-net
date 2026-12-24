using Ziarno.Polish;

namespace Ziarno.Tests;

/// <summary>Polish names in inflected forms (tool arguments from a model) and Polish plural forms after a number.</summary>
public sealed class PolishTests
{
    [Theory]
    [InlineData("Hurtowni Testowej", "Hurtownia Testowa sp. z o.o.")]
    [InlineData("hurtowni testowej", "HURTOWNIA TESTOWA")]
    [InlineData("Kowalskiego", "Jan Kowalski")]
    [InlineData("Kowalskiej", "Anna Kowalska")]
    [InlineData("Kaczmarka", "Piotr Kaczmarek")]
    [InlineData("Marka", "Marek Nowak")]
    [InlineData("Biedronce", "Biedronka")]
    [InlineData("Pradze", "Praga Sp. z o.o.")]
    [InlineData("Piotrze", "Piotr Wiśniewski")]
    [InlineData("zolkiewskiej", "Maria Żółkiewska")]
    [InlineData("Kwiatów Oli", "Kwiaty Ola")]
    [InlineData("Ewie", "Salon Ewa")]
    [InlineData("Testowa Hurtownia", "Hurtownia Testowa")]
    [InlineData("Biura Podatkowego", "Biuro Podatkowe Rachmistrz")]
    [InlineData("PZU", "PZU SA")]
    [InlineData("Apteka 2", "Apteka 2 przy Rynku")]
    [InlineData("firmy Bukiet sp. z o.o.", "Bukiet sp. z o.o.")]
    [InlineData("KWIATY OLI", "Kwiaty Ola")] // query in capital letters
    [InlineData("DLA JANA NOWAKA", "Jan Nowak")]
    [InlineData("dla Pana Jana Kowalskiego", "Jan Kowalski")]
    [InlineData("u Kasi", "Salon Kasia")]
    [InlineData("Zosi", "Zosia Nowak")]
    [InlineData("Biura Pracy", "Biuro Pracy i Doradztwa")]
    [InlineData("do Urzędu Skarbowego", "Urząd Skarbowy w Gdańsku")] // ą↔ę alternation
    [InlineData("dla Jana Gołębia", "Jan Gołąb")]
    [InlineData("pod Dębem", "Restauracja Pod Dębem")]
    [InlineData("dla Jana Stępnia", "Jan Stępień")] // fleeting e after the soft "i"
    [InlineData("Skład Węgla", "Skład Węgiel")]
    [InlineData("dla Jana Szczygła", "Jan Szczygieł")]
    [InlineData("dla Braci Kowalskich", "Bracia Kowalscy sp. j.")] // plural of adjectival surnames
    [InlineData("w Sądzie Rejonowym", "Sąd Rejonowy w Gdyni")] // short "-dzie": Sąd → Sądzie
    [InlineData("w Ładzie", "Ład i Porządek s.c.")]
    public void Inflected_name_matches(string query, string name) =>
        Assert.True(PolishNames.Matches(name, PolishNames.Terms(query)), $"\"{query}\" should match \"{name}\"");

    [Theory]
    [InlineData("mark", "Piotr Kaczmarek")]
    [InlineData("Apteka 2", "Apteka 1")]
    [InlineData("BP", "IT Serwis")]
    [InlineData("Ola", "Olaf Kowalski")]
    [InlineData("Wody", "Wódka Wyborowa")]
    [InlineData("Hurtowni Testowej", "Hurtownia Centralna")]
    [InlineData("sp. z o.o.", "Bukiet sp. z o.o.")]
    [InlineData("dla Jana Nowaka", "Jan Nowakowski")] // a derivational suffix makes a different surname
    [InlineData("dla Jana Kowala", "Jan Kowalski")]
    [InlineData("Piotra Mazura", "Piotr Mazurek")]
    [InlineData("Marka", "Markowski Transport")]
    [InlineData("Biuro Pracy", "Biuro Prawne")]
    [InlineData("u Kasi", "Kasa Fiskalna")]
    public void Name_does_not_match(string query, string name) =>
        Assert.False(PolishNames.Matches(name, PolishNames.Terms(query)), $"\"{query}\" should not match \"{name}\"");

    private sealed record Firm(string Name, string Nip);

    private static readonly Firm[] Firms =
    [
        new("Kwiaty Ola", "1234563218"),
        new("Kwiaty Ola Bis", "5842736420"),
        new("Kwiaty Polne sp. j.", "5840001122"),
        new("Hurtownia Bałtyk sp. z o.o.", "5830001122"),
    ];

    [Fact]
    public void One_candidate_several_or_none()
    {
        var unique = PolishNames.Find("Hurtowni Bałtyk", Firms, f => f.Name);
        Assert.Equal(NameMatchKind.Unique, unique.Kind);
        Assert.Equal("5830001122", unique.Single!.Nip);

        // A full match wins: "Kwiaty Ola" before "Kwiaty Ola Bis".
        Assert.Equal("Kwiaty Ola", PolishNames.Find("Kwiatów Oli", Firms, f => f.Name).Single!.Name);

        var ambiguous = PolishNames.Find("Kwiaty", Firms, f => f.Name);
        Assert.Equal(NameMatchKind.Ambiguous, ambiguous.Kind);
        Assert.Equal(3, ambiguous.Candidates.Count);
        Assert.Equal(
            "'Kwiaty' matches several items: Kwiaty Ola; Kwiaty Ola Bis; Kwiaty Polne sp. j.. Ask the user which one they mean; do not choose yourself.",
            ambiguous.Describe(f => f.Name, "Kwiaty"));

        // Full match with alternations and short words in the name: "Urzędu" covers "Urząd", "Sądzie" covers "Sąd", "Marka" covers "Marek".
        string[] offices = ["Urząd Skarbowy", "Urząd Skarbowy w Gdańsku"];
        var office = PolishNames.Find("do Urzędu Skarbowego", offices, o => o);
        Assert.Equal(NameMatchKind.Unique, office.Kind);
        Assert.Equal("Urząd Skarbowy", office.Single);
        Assert.Equal("Sąd Rejonowy", PolishNames.Find("w Sądzie Rejonowym", ["Sąd Rejonowy w Gdyni", "Sąd Rejonowy"], s => s).Single);
        Assert.Equal("Marek Nowak", PolishNames.Find("dla Marka Nowaka", ["Marek Nowak", "Marek Nowak Transport"], s => s).Single);
        Assert.Equal("Biedronka", PolishNames.Find("w Biedronce", ["Biedronka Bis", "Biedronka"], s => s).Single);

        var none = PolishNames.Find("Złotej Rybki", Firms, f => f.Name);
        Assert.Equal(NameMatchKind.None, none.Kind);
        Assert.StartsWith("No item matching 'Złotej Rybki' was found", none.Describe(f => f.Name, "Złotej Rybki"), StringComparison.Ordinal);
    }

    [Fact]
    public void Custom_words_are_skipped_and_a_filter_for_the_database()
    {
        Assert.True(PolishNames.Matches("SER ŻÓŁTY GOUDA", PolishNames.Terms("2 kg żółtego sera", ["kg"]).Where(t => !t.Exact).ToList()));
        Assert.Equal("hurto", PolishNames.Prefilter(PolishNames.Terms("Hurtowni Testowej")));
        Assert.Null(PolishNames.Prefilter(PolishNames.Terms("sp. z o.o.")));
        Assert.Equal("123456789", PolishNames.PhoneKey("+48 (12) 345-67-89"));
    }

    [Theory]
    [InlineData(0, "0 terminów")]
    [InlineData(1, "1 termin")]
    [InlineData(2, "2 terminy")]
    [InlineData(4, "4 terminy")]
    [InlineData(5, "5 terminów")]
    [InlineData(11, "11 terminów")]
    [InlineData(12, "12 terminów")]
    [InlineData(14, "14 terminów")]
    [InlineData(21, "21 terminów")]
    [InlineData(22, "22 terminy")]
    [InlineData(112, "112 terminów")]
    [InlineData(1002, "1002 terminy")]
    [InlineData(-3, "-3 terminy")]
    public void Plural_form_after_a_number(long count, string expected) =>
        Assert.Equal(expected, PolishPlural.Format(count, "termin", "terminy", "terminów"));

    [Fact]
    public void Fractions_take_the_genitive_singular()
    {
        Assert.Equal("1,5 godziny", PolishPlural.Format(1.5m, "godzina", "godziny", "godzin", "godziny"));
        Assert.Equal("2,5 kilograma", PolishPlural.Format(2.5m, "kilogram", "kilogramy", "kilogramów", "kilograma"));
        Assert.Equal("3 kilogramy", PolishPlural.Format(3.0m, "kilogram", "kilogramy", "kilogramów", "kilograma"));
    }

    /// <summary>
    /// An application with InvariantGlobalization (the Native AOT samples) knows only the invariant culture. The mode is fixed when the process
    /// starts, so the test runs this test assembly a second time, with the fraction test only.
    /// </summary>
    [Fact]
    public async Task Fractions_work_without_culture_data()
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(PolishTests).Assembly.Location);
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(PolishTests).FullName}.{nameof(Fractions_take_the_genitive_singular)}");
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        using var process = System.Diagnostics.Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var log = await output + await error;
            Assert.Contains("Total: 1", log, StringComparison.Ordinal);
            Assert.True(process.ExitCode == 0, log);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    [Theory]
    [InlineData("0.001", "0,001 kilograma")]
    [InlineData("-0.004", "-0,004 kilograma")]
    [InlineData("1.999", "1,999 kilograma")]
    [InlineData("1.6666666666666666666666666667", "1,67 kilograma")]
    [InlineData("2.50", "2,5 kilograma")]
    [InlineData("0.0", "0 kilogramów")]
    [InlineData("1.0", "1 kilogram")]
    [InlineData("-1.0", "-1 kilogram")]
    [InlineData("101", "101 kilogramów")]
    [InlineData("112", "112 kilogramów")]
    [InlineData("-122", "-122 kilogramy")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335 kilogramów")]
    public void Decimal_keeps_its_value_and_takes_the_matching_form(string count, string expected) =>
        Assert.Equal(expected, PolishPlural.Format(
            decimal.Parse(count, System.Globalization.CultureInfo.InvariantCulture), "kilogram", "kilogramy", "kilogramów", "kilograma"));

    [Fact]
    public void Plural_form_works_for_the_whole_range_of_long()
    {
        Assert.Equal("terminów", PolishPlural.Form(long.MinValue, "termin", "terminy", "terminów"));   // …808
        Assert.Equal("terminów", PolishPlural.Form(long.MaxValue, "termin", "terminy", "terminów"));   // …807
    }

    /// <summary>The database filter must let through every name that <see cref="PolishNames.Matches"/> would accept.</summary>
    [Theory]
    [InlineData("Dębu", "Dąb")]
    [InlineData("Dębem", "Dąb")]
    [InlineData("DLA DĘBU", "Dąb")]
    [InlineData("Urzędu", "Urząd")]
    [InlineData("Gołębia", "Gołąb")]
    [InlineData("Marka", "Marek")]
    [InlineData("Kaczmarka", "Kaczmarek")]
    [InlineData("Stępnia", "Stępień")]
    [InlineData("Park", "Parek")]
    [InlineData("Ełkiem", "Ełek")]
    [InlineData("Morza", "Morze")]
    [InlineData("Oli", "Ola")]
    [InlineData("Pradze", "Praga")]
    [InlineData("Wysockiego", "Wysoccy")]
    [InlineData("Kowalskiego", "Kowalscy")]
    [InlineData("Dębu Nowaka", "Nowak Dąb")]
    public void Prefilter_lets_through_a_matching_name(string query, string name)
    {
        var terms = PolishNames.Terms(query);
        Assert.True(PolishNames.Matches(name, terms));
        Assert.Contains(PolishNames.Prefilter(terms)!, PolishNames.Fold(name), StringComparison.Ordinal);
    }

    /// <summary>An acronym is compared character for character, without the alternation ą/ę, so the filter and the match agree.</summary>
    [Theory]
    [InlineData("DĘB", "Dąb", false)]
    [InlineData("DĘB2", "Dąb2", false)]
    [InlineData("LSCKI", "Lsccy", false)]
    [InlineData("DĘB", "DĘB SA", true)]
    [InlineData("DĄB", "Dąb", true)]
    [InlineData("DEB", "Dęb", true)]
    public void Acronym_matches_without_alternations_and_agrees_with_the_prefilter(string query, string name, bool matches)
    {
        var terms = PolishNames.Terms(query);

        Assert.True(Assert.Single(terms).Exact);
        Assert.Equal(matches, PolishNames.Matches(name, terms));
        Assert.Equal(matches, PolishNames.Fold(name).Contains(PolishNames.Prefilter(terms)!, StringComparison.Ordinal));
        Assert.Equal(matches ? NameMatchKind.Unique : NameMatchKind.None, PolishNames.Find(query, [name], n => n).Kind);
    }
}

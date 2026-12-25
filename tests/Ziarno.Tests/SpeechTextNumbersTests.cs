namespace Ziarno.Tests;

/// <summary>Numbers in text prepared for speech synthesis: arithmetic, footnotes given as links and Polish thousands separators.</summary>
public sealed class SpeechTextNumbersTests
{
    /// <summary>An asterisk between digits is multiplication or a power; removing it like italics would merge the numbers.</summary>
    [Theory]
    [InlineData("Razem: 10*5 zł + 20*3 zł", "Razem: 10*5 zł + 20*3 zł")]
    [InlineData("Objętość to 2*3*4 metry", "Objętość to 2*3*4 metry")]
    [InlineData("To 2**10 = 1024, a 2**8 = 256", "To 2**10 = 1024, a 2**8 = 256")]
    [InlineData("Razem 10*5 zł, *bez rabatu*.", "Razem 10*5 zł, bez rabatu.")]
    [InlineData("*Razem: 10*5 zł*", "Razem: 10*5 zł")]
    public void Multiplication_does_not_merge_numbers(string text, string expected) =>
        Assert.Equal(expected, SpeechText.ToSpeakable(text));

    /// <summary>A footnote number given as a link is not appended to the number before it; a link with a number after a space stays in the text.</summary>
    [Theory]
    [InlineData("Opłata wynosi 15[1](https://a.pl/cennik) zł.", "Opłata wynosi 15 zł.")]
    [InlineData("Zgodnie z art. 15[2](https://a.pl)[3](https://b.pl) opłata wynosi **20**[1](https://a.pl) zł.", "Zgodnie z art. 15 opłata wynosi 20 zł.")]
    [InlineData("Faktura [123](https://a.pl/f/123) czeka.", "Faktura 123 czeka.")]
    [InlineData("Raport [2026](https://a.pl).", "Raport 2026.")]
    public void Footnote_link_next_to_a_number_is_removed(string text, string expected) =>
        Assert.Equal(expected, SpeechText.ToSpeakable(text));

    [Theory]
    [InlineData("Zgodnie z art.[15](https://a.pl) ustawy", true, "Zgodnie z art.15 ustawy")]
    [InlineData("Zgodnie z ust. [2](https://a.pl) umowy", true, "Zgodnie z ust. 2 umowy")]
    [InlineData("Przyszło 15[1](https://a.pl) osób", true, "Przyszło 15 osób")]
    [InlineData("Przyszło 15[1](https://a.pl) osób", false, "Przyszło 15 1 osób")]
    public void Number_in_a_link_does_not_change_an_amount_or_an_article(string text, bool strip, string expected) =>
        Assert.Equal(expected, SpeechText.ToSpeakable(text, new SpeechTextOptions { StripCitations = strip }));

    /// <summary>A thousands separator (an ordinary or non-breaking space) is not a place to cut a sentence that is too long while there is another space.</summary>
    [Theory]
    [InlineData(' ')]
    [InlineData('\u00A0')]
    public void SplitSentences_does_not_cut_a_number_at_its_thousands_separator(char space)
    {
        var text = $"Łączna kwota wynagrodzenia wynosi 12{space}500 zł brutto miesięcznie";

        Assert.Equal(
            ["Łączna kwota wynagrodzenia wynosi", $"12{space}500 zł brutto miesięcznie"],
            SpeechText.SplitSentences(text, 37));

        // Numbers only: still a cut at a space, not inside a number.
        Assert.Equal(["600 700 800", "601 701 801", "602 702 802"], SpeechText.SplitSentences("600 700 800 601 701 801 602 702 802", 14));
    }

    [Fact]
    public void Text_that_looks_like_an_internal_token_does_not_repeat_protected_code()
    {
        var text = "`" + new string('a', 1000) + "` " + string.Concat(Enumerable.Repeat("\uE000ZSP0\uE001", 100));
        var spoken = SpeechText.ToSpeakable(text);
        Assert.True(spoken.Length <= text.Length, $"{text.Length} characters became {spoken.Length}.");
        Assert.StartsWith(new string('a', 1000) + " ZSP0", spoken, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[![logo](a.png)](https://x.pl) end", "logo end")]
    [InlineData("[see [the act](u) now](v)", "see the act now")]
    [InlineData("[a [b](c](d) e)", "a [b](c e)")]
    [InlineData("[wiki](https://x.pl/a_(b)) end", "wiki end")]
    [InlineData("[open [act](u)", "[open act")]
    [InlineData("[15](u)[20](v)", "15 20")]
    [InlineData("x[a\nb](u)", "x[a\nb](u)")]
    public void Links_are_replaced_with_their_labels(string text, string expected) =>
        Assert.Equal(expected, SpeechText.ToSpeakable(text, new SpeechTextOptions { StripCitations = false }));

    /// <summary>A separator is decided by the text that remains right before and after the label, also when that text comes from other links.</summary>
    [Theory]
    [InlineData("1[1[1[1234](u)](u)](u)", "1 1 1 1234", "1 1 1 1234")]
    [InlineData("1[[1234](u)](v)", "1 1234", "1 1234")]
    [InlineData("1[[1234](u)5](v)", "1 12345", "1 12345")]
    [InlineData("1[[1234](u)[5678](v)](w)", "1 1234 5678", "1 1234 5678")]
    [InlineData("1[a[2222](u)](v)3", "1a22223", "1a22223")]
    [InlineData("1[2[3](u)](v)", "1 2 3", "1 2")]
    [InlineData("1[[3](u)](v)", "1 3", "1")]
    [InlineData("x[1[2](u)](v)", "x1 2", "x1")]
    [InlineData("x[[3](u)](v) y", "x3 y", "x y")]
    [InlineData("1[![](a.png)](u)2", "12", "12")]
    [InlineData("15[1](u)[2](v)", "15 1 2", "15")]
    [InlineData("15[1](u)[2345](v)", "15 1 2345", "15 2345")]
    public void Numbers_in_nested_links_stay_apart(string text, string withFootnotes, string withoutFootnotes)
    {
        Assert.Equal(withFootnotes, SpeechText.ToSpeakable(text, new SpeechTextOptions { StripCitations = false }));
        Assert.Equal(withoutFootnotes, SpeechText.ToSpeakable(text, new SpeechTextOptions { StripCitations = true }));
    }

    [Theory]
    [InlineData("[")]
    [InlineData("[a")]
    [InlineData("[a](")]
    public void Incomplete_markup_is_read_without_allocating_a_link_map(string unit)
    {
        var input = string.Concat(Enumerable.Repeat(unit, 200_000 / unit.Length));
        var settings = new SpeechTextOptions { MaxChars = 150_000 };
        _ = SpeechText.ToSpeakable(unit, settings);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var spoken = SpeechText.ToSpeakable(input, settings);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(input[..149_999] + "…", spoken);
        Assert.True(allocated < 16L * input.Length, $"Allocated {allocated} bytes for {input.Length} characters.");
    }

    [Theory]
    [InlineData("  (  A \t , \tB  )  ", "(A, B)")]
    [InlineData("x\ty \tz", "x\ty z")]
    [InlineData("a\t] b  …", "a] b…")]
    [InlineData("a\u00A0b\n\t \nc\t", "a\u00A0b\n\nc")]
    [InlineData("x [  y  ]  !", "x [y]!")]
    [InlineData("[link](url)  i  tekst", "link i tekst")]
    [InlineData("Zdanie ( [S1, S2] ).", "Zdanie.")]
    public void Trimming_a_line_preserves_single_tabs_and_the_content_of_brackets(string text, string expected) =>
        Assert.Equal(expected, SpeechText.ToSpeakable(text));

    public static TheoryData<string> RepeatedMarkup => ["brackets", "labels", "digits", "urls", "nested", "stars", "heading", "closers"];

    /// <summary>Text built to make a scanner start over at every character; each has about 200 000 characters.</summary>
    [Theory]
    [MemberData(nameof(RepeatedMarkup))]
    public void Repeated_markup_is_read_in_linear_time(string kind)
    {
        static string Times(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        var text = kind switch
        {
            "brackets" => Times("[", 200_000),
            "labels" => Times("[", 40_000) + "x" + Times("](a)", 40_000),
            "digits" => Times("1[", 33_000) + "1" + Times("](a)", 33_000),
            "urls" => Times("[a](", 50_000),
            "nested" => Times("[a", 100_000) + "]",
            "stars" => Times(" *a", 66_000),
            "heading" => "# a" + new string(' ', 200_000) + "b",
            _ => Times(")", 200_000) + " x",
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var spoken = SpeechText.ToSpeakable(text, new SpeechTextOptions { MaxChars = 150_000 });
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"It took {watch.Elapsed.TotalSeconds:0.0} s.");
        Assert.NotEmpty(spoken);
        if (kind == "labels")
        {
            Assert.Equal("x", spoken);
        }
    }

    [Fact]
    public void SplitSentences_does_not_copy_the_rest_of_a_long_sentence_for_every_chunk()
    {
        var text = new string('x', 100_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var chunks = SpeechText.SplitSentences(text, 1);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(100_000, chunks.Count);
        Assert.True(allocated < 50_000_000, $"{allocated} bytes allocated.");
    }
}

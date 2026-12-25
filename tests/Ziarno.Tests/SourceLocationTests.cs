using Ziarno.Verification;

namespace Ziarno.Tests;

public sealed class SourceLocationTests
{
    [Fact]
    public void Quotes_with_a_block_marker_or_page_label_match_the_original_span()
    {
        SourcePage[] pages = [new(1, "Tekst przed. Trasa Kraków-Warszawa. Tekst po.")];
        foreach (var quote in new[] { "> Trasa Kraków-Warszawa", "[str. 1] Trasa Kraków-Warszawa" })
        {
            var marked = AnswerVerifier.LocateQuote(quote, pages);
            Assert.True(marked.Found);
            Assert.True(AnswerVerifier.VerifySpan(pages, marked.Page!.Value, marked.PageStart!.Value, marked.Length, quote, normalizedTextComparison: true).IsVerified);
            Assert.False(AnswerVerifier.VerifySpan(pages, marked.Page!.Value, marked.PageStart!.Value + 1, marked.Length, quote, normalizedTextComparison: true).IsVerified);
        }
    }

    [Fact]
    public void MergeLineBoxes_keeps_low_glyphs_in_their_line()
    {
        var merged = AnswerVerifier.MergeLineBoxes(
        [
            new(0.10, 0.200, 0.08, 0.014), new(0.185, 0.2075, 0.008, 0.001), new(0.20, 0.200, 0.05, 0.014),
            new(0.251, 0.200, 0.005, 0.004), new(0.258, 0.211, 0.004, 0.003),
            new(0.10, 0.220, 0.12, 0.014),
        ]);

        Assert.Equal([(0.10, 0.262), (0.10, 0.22)], merged.Select(b => (Math.Round(b.Left, 3), Math.Round(b.Right, 3))));
    }
}

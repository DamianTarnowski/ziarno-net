using System.Text.RegularExpressions;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>Regex matching with a timeout that survives a paused thread but still stops a text that is really too hard.</summary>
public sealed class RegexRetryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Paused_thread_does_not_break_a_match(int stalls)
    {
        var calls = 0;
        Assert.Equal("ok", RegexRetry.Run(0, _ => ++calls <= stalls ? throw new RegexMatchTimeoutException() : "ok"));
        Assert.Equal(stalls + 1, calls);
    }

    [Fact]
    public void Text_that_really_takes_too_long_still_ends_with_an_error()
    {
        var regex = new Regex("^(a+)+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(30));
        var text = new string('a', 60) + "!";
        Assert.Throws<RegexMatchTimeoutException>(() => regex.MatchWithRetry(text));
        Assert.Throws<RegexMatchTimeoutException>(() => regex.ReplaceWithRetry(text, _ => "x"));

        var calls = 0;
        Assert.Throws<RegexMatchTimeoutException>(() => RegexRetry.Run<int, int>(0, _ => { calls++; throw new RegexMatchTimeoutException(); }));
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(@"\d+", "a1b22c333")]
    [InlineData(@"\d+", "no digits")]
    [InlineData(@"\d+", "12")]
    [InlineData(@"\d+", "")]
    [InlineData(@"(?<!\d )\d{2}", "12 34 56 a78")] // a lookbehind must see the text before the start position
    [InlineData(@"\bab", "ab abab xab ab")]
    [InlineData(@"^a", "aaa")]
    [InlineData(@"x*", "axxb")] // empty matches
    [InlineData(@"(?=(\d{3}))", "12345")]
    [InlineData(@"$", "abc")]
    public void Results_are_the_same_as_from_Regex(string pattern, string text)
    {
        var regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        var (expected, actual) = (new List<string>(), new List<string>());
        Assert.Equal(regex.Replace(text, Mark(expected)), regex.ReplaceWithRetry(text, Mark(actual)));
        Assert.Equal(expected, actual);
        Assert.Equal(regex.Matches(text).Select(m => (m.Index, m.Value)), regex.MatchesWithRetry(text).Select(m => (m.Index, m.Value)));

        static MatchEvaluator Mark(List<string> seen) => match =>
        {
            seen.Add($"{match.Index}:{match.Value}");
            return $"<{seen.Count}>";
        };
    }
}

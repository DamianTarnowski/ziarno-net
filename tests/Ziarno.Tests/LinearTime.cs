using System.Diagnostics;

namespace Ziarno.Tests;

/// <summary>
/// Checks that time grows in proportion to the length of the text. One long text takes as long as four texts a quarter of its length, and
/// about 4 times longer when the growth is quadratic. The shortest of several measurements are compared instead of using a limit in seconds.
/// Both do the same amount of work, because under a processor quota (cgroup) a short measurement fits between two pauses and a long one does
/// not, and linear code would then look quadratic. A class with such a test belongs to <see cref="TimingSensitiveCollection"/>.
/// </summary>
internal static class LinearTime
{
    private const int Parts = 4;
    private const double MaxGrowth = 2.5;

    internal static void Check(string what, int size, Func<int, string> make, Action<string> run)
    {
        var (small, large) = (make(size / Parts), make(size));
        var (quick, slow) = (double.MaxValue, double.MaxValue);
        for (var round = 1; round <= 15; round++)
        {
            quick = Math.Min(quick, Measure(run, small, Parts));
            slow = Math.Min(slow, Measure(run, large, 1));
            if (round >= 3 && slow < quick * MaxGrowth) return;
        }

        Assert.Fail($"{what}: one long text takes {slow / quick:0.0} times longer than {Parts} short ones of the same total length ({slow:0.00} and {quick:0.00} ms).");
    }

    private static double Measure(Action<string> run, string text, int times)
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < times; i++) run(text);
        return watch.Elapsed.TotalMilliseconds;
    }
}

/// <summary>
/// Tests that measure time do not run in parallel with other tests: beside thousands of them in the same process, most of the measured time
/// would be garbage collection pauses of the whole process.
/// </summary>
[CollectionDefinition(nameof(TimingSensitiveCollection), DisableParallelization = true)]
public sealed class TimingSensitiveCollection;

[Collection(nameof(TimingSensitiveCollection))]
public sealed class LinearTimeTests
{
    [Fact]
    public void Linear_growth_passes_and_quadratic_growth_does_not()
    {
        LinearTime.Check("linear", 4_000_000, static n => new string('a', n), static text => Assert.Equal(text.Length, text.Count(static c => c == 'a')));
        var error = Assert.ThrowsAny<Exception>(() => LinearTime.Check("quadratic", 8_000, static n => new string('a', n), static text =>
        {
            var pairs = 0L;
            foreach (var first in text) foreach (var second in text) pairs += first == second ? 1 : 0;
            Assert.Equal((long)text.Length * text.Length, pairs);
        }));
        Assert.Contains("times longer", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Trimming_a_truncated_answer_reads_a_long_run_of_closing_characters_once() =>
        LinearTime.Check("closing characters", 40_000, static n => "First sentence. x" + new string('*', n) + "y",
            static text => Assert.Equal("First sentence.", ChatOutcomeExtensions.TrimToCompleteSentence(text)));

    [Fact]
    public void Links_nested_after_digits_are_copied_once() =>
        LinearTime.Check("nested links", 40_000, static n => string.Concat(Enumerable.Repeat("1[", n)) + "1234" + string.Concat(Enumerable.Repeat("](u)", n)),
            static text => Assert.StartsWith("1 1 ", SpeechText.ToSpeakable(text, new SpeechTextOptions { StripCitations = false, MaxChars = text.Length }), StringComparison.Ordinal));
}

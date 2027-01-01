using System.Text;
using System.Text.RegularExpressions;

namespace Ziarno.Tools;

/// <summary>
/// Matching with a timeout that survives a paused thread. The timeout of an expression is wall clock time, so on an overloaded server even
/// a text of a hundred characters exceeded it. In that case only the match is repeated. A text that really takes too long exceeds the
/// timeout every time and the error reaches the caller, so nothing passes unchecked. For
/// <see cref="RegexOptions.RightToLeft"/> or <c>\G</c>, retry a single match at an explicit start
/// position. Iterating over matches assumes an ordinary left-to-right search.
/// </summary>
internal static class RegexRetry
{
    private const int Attempts = 3;

    /// <summary>Like <see cref="Regex.Match(string, int)"/>.</summary>
    internal static Match MatchWithRetry(this Regex regex, string text, int start = 0) => Run((regex, text, start), static s => s.regex.Match(s.text, s.start));

    /// <summary>Like <see cref="Regex.Matches(string)"/>, with a separate timeout for every match.</summary>
    internal static IEnumerable<Match> MatchesWithRetry(this Regex regex, string text)
    {
        for (var match = regex.MatchWithRetry(text); match.Success; match = regex.MatchWithRetry(text, match.Index + Math.Max(match.Length, 1)))
        {
            yield return match;
            if (match.Index + Math.Max(match.Length, 1) > text.Length)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Like <see cref="Regex.Replace(string, MatchEvaluator)"/>. <paramref name="evaluator"/> gets every match exactly once, also after
    /// a retry, because it counts occurrences and assigns placeholders.
    /// </summary>
    internal static string ReplaceWithRetry(this Regex regex, string text, MatchEvaluator evaluator)
    {
        StringBuilder? result = null;
        var copied = 0;
        foreach (var match in regex.MatchesWithRetry(text))
        {
            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, match.Index - copied).Append(evaluator(match));
            copied = match.Index + match.Length;
        }

        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    internal static TResult Run<TState, TResult>(TState state, Func<TState, TResult> match)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return match(state);
            }
            catch (RegexMatchTimeoutException) when (attempt < Attempts)
            {
                // The thread was paused or the text is too hard. The next attempt decides.
            }
        }
    }
}

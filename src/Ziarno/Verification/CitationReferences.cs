using System.Globalization;
using System.Text.RegularExpressions;

namespace Ziarno.Verification;

// Grammar shared by the verifier and the list of citations of a RAG answer.
internal static partial class CitationReferences
{
    internal const string Expression = @"\[(?<source>\d{1,3})(?:[\p{Zs}\t]*[,;،؛，；、][\p{Zs}\t]*(?<source>\d{1,3}))*\]";

    [GeneratedRegex(Expression)]
    internal static partial Regex Pattern();

    internal static IEnumerable<int> Read(string text)
    {
        foreach (Match match in Pattern().Matches(text))
        {
            foreach (Capture source in match.Groups["source"].Captures)
            {
                yield return ReadDecimalDigits(source.ValueSpan);
            }
        }
    }

    // The groups in the regular expression contain only Unicode decimal digits.
    internal static int ReadDecimalDigits(ReadOnlySpan<char> digits)
    {
        var number = 0;
        foreach (var digit in digits)
        {
            number = number * 10 + CharUnicodeInfo.GetDecimalDigitValue(digit);
        }
        return number;
    }

    // The number parser stays independent of the environment's culture. Positions in the text do not change.
    internal static string NormalizeDecimalDigits(string text)
    {
        char[]? normalized = null;
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (!char.IsAscii(character) && CharUnicodeInfo.GetDecimalDigitValue(character) is >= 0 and var digit)
            {
                normalized ??= text.ToCharArray();
                normalized[i] = (char)('0' + digit);
            }
        }
        return normalized is null ? text : new string(normalized);
    }
}

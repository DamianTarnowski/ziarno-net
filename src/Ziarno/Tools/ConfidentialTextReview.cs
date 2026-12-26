using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ziarno.Audit;
using Ziarno.Polish;
using Ziarno.Verification;

namespace Ziarno.Tools;

/// <summary>Position of a protected value in the draft text. The record contains the rule identifier and the UTF-16 range.</summary>
/// <param name="RuleId">Identifier of the application's rule, or <c>attachment-extraction</c> when an attachment could not be read in full.</param>
/// <param name="Kind">
/// <c>name</c>, <c>nip</c>, <c>amount</c> or <c>incomplete_extraction</c>. When <see cref="ZiarnoTexts.Language"/> is Polish, Ziarno
/// keeps the earlier values: <c>nip</c>, <c>niepełny_odczyt</c> and the rule identifier <c>odczyt-załącznika</c>.
/// </param>
/// <param name="Start">Start of the range in UTF-16 characters.</param>
/// <param name="Length">Length of the range in UTF-16 characters.</param>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record ConfidentialTextFinding(string RuleId, string Kind, int Start, int Length);

/// <summary>Result of checking a draft text against the application's list of confidential names, Polish tax IDs (NIP) and amounts.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed partial class ConfidentialTextReview
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private ConfidentialTextReview(string version, IReadOnlyList<ConfidentialTextFinding> findings)
    {
        Version = version;
        Findings = findings;
    }

    public string Version { get; }
    public IReadOnlyList<ConfidentialTextFinding> Findings { get; }

    /// <summary>
    /// Checks the draft text. The dictionary keys are rule identifiers. The hash covers the exact text and the current rule values.
    /// </summary>
    public static ConfidentialTextReview Check(string text, IReadOnlyDictionary<string, string> names,
        IReadOnlyDictionary<string, string> taxIds, IReadOnlyDictionary<string, decimal> amounts)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(taxIds);
        ArgumentNullException.ThrowIfNull(amounts);

        var nameRules = names.OrderBy(rule => rule.Key, StringComparer.Ordinal).ToArray();
        var taxRules = taxIds.OrderBy(rule => rule.Key, StringComparer.Ordinal).ToArray();
        var amountRules = amounts.OrderBy(rule => rule.Key, StringComparer.Ordinal).ToArray();
        var version = CalculateVersion(text, nameRules, taxRules, amountRules);
        var findings = new List<ConfidentialTextFinding>();
        if (nameRules.Length > 0) FindNames(text, nameRules, findings);
        if (taxRules.Length > 0) FindTaxIds(text, taxRules, findings);
        if (amountRules.Length > 0) FindAmounts(text, amountRules, findings);

        var ordered = findings.OrderBy(finding => finding.Start).ThenBy(finding => finding.Length)
            .ThenBy(finding => finding.Kind, StringComparer.Ordinal).ThenBy(finding => finding.RuleId, StringComparer.Ordinal).ToArray();
        return new(version, Array.AsReadOnly(ordered));
    }

    private static void FindNames(string text, KeyValuePair<string, string>[] rules, List<ConfidentialTextFinding> findings)
    {
        var words = ReadNameWords(text);
        foreach (var (id, rawName) in rules)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(rawName);
            var name = rawName.Trim();
            if (!name.EnumerateRunes().Any(Rune.IsLetterOrDigit))
                throw new ArgumentException($"Rule {id} requires a name that contains a word.", nameof(rules));
            var exact = FindLiteralNames(text, name);
            foreach (var (start, end) in exact)
                findings.Add(new(id, "name", start, end - start));

            var nameWords = ReadNameWords(name);
            if (nameWords.Length == 0)
                continue;
            var terms = nameWords.Select(word => PolishNames.Terms(word.Comparable.ToLowerInvariant())).ToArray();
            var uppercaseName = nameWords.Length > 1 && name.Where(char.IsLetter).All(char.IsUpper);

            var literalIndex = 0;
            for (var start = 0; start + terms.Length <= words.Length; start++)
            {
                var first = words[start];
                var last = words[start + terms.Length - 1];
                while (literalIndex < exact.Count && exact[literalIndex].End < last.End)
                    literalIndex++;
                if (literalIndex < exact.Count && exact[literalIndex].Start <= first.Start && last.End <= exact[literalIndex].End)
                    continue;

                var matched = true;
                for (var index = 0; index < terms.Length; index++)
                {
                    var current = words[start + index];
                    var expected = nameWords[index];
                    if (index > 0)
                    {
                        var priorEnd = words[start + index - 1].End;
                        var expectedEnd = nameWords[index - 1].End;
                        if (!MatchesNameGap(name.AsSpan(expectedEnd, expected.Start - expectedEnd),
                            text.AsSpan(priorEnd, current.Start - priorEnd)))
                        {
                            matched = false;
                            break;
                        }
                    }

                    if (MatchesNameWord(expected, terms[index], current, uppercaseName))
                        continue;
                    matched = false;
                    break;
                }

                if (matched)
                    findings.Add(new(id, "name", first.Start, last.End - first.Start));
            }
        }
    }

    private static List<(int Start, int End)> FindLiteralNames(string text, string name)
    {
        var found = new List<(int Start, int End)>();
        for (var offset = 0; offset < text.Length;)
        {
            var start = text.IndexOf(name, offset, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
                break;
            var end = start + name.Length;
            if ((start == 0 || !IsNamePart(text, start - 1)) && (end == text.Length || !IsNamePart(text, end)))
                found.Add((start, end));
            offset = start + 1;
        }
        return found;
    }

    private static NameWord[] ReadNameWords(string text) => Words().Matches(text)
        .Select(match =>
        {
            var raw = ComposedLetters.Join(match.Value.Normalize()).Replace("\u00ad", "", StringComparison.Ordinal);
            return new NameWord(raw, raw.Replace("x", "ks", StringComparison.Ordinal).Replace("X", "KS", StringComparison.Ordinal),
                match.Index, match.Index + match.Length);
        })
        .Where(word => PolishNames.Terms(word.Raw.ToLowerInvariant()).Count > 0).ToArray();

    private static bool MatchesNameWord(NameWord expected, IReadOnlyList<NameTerm> terms, NameWord observed, bool uppercaseName)
    {
        if (IsShortXWord(expected.Raw) || IsShortXWord(observed.Raw)
            || (!uppercaseName && IsShortUppercaseId(expected.Raw)))
            return expected.Raw.Equals(observed.Raw, StringComparison.OrdinalIgnoreCase);
        if (PolishNames.Matches(observed.Comparable, terms))
            return true;
        if (terms.Any(term => term.Exact))
            return false;
        if (PolishNames.Matches(expected.Comparable, PolishNames.Terms(observed.Comparable.ToLowerInvariant())))
            return true;

        // In the Polish inflection "Orzeł" → "Orła", the mobile e disappears and rz also changes to r.
        var expectedStem = PolishNames.Stem(expected.Comparable);
        var observedStem = PolishNames.Stem(observed.Comparable);
        return (expectedStem.EndsWith("rzel", StringComparison.Ordinal) || observedStem.EndsWith("rzel", StringComparison.Ordinal))
            && StaticNameStem(expectedStem) == StaticNameStem(observedStem);
    }

    private static bool IsShortXWord(string word) =>
        word.Length is >= 2 and <= 3 && word.Contains('x', StringComparison.OrdinalIgnoreCase);

    private static bool IsShortUppercaseId(string word) =>
        word.Length is >= 2 and <= 3 && word.Any(char.IsUpper)
        && word.All(character => char.IsUpper(character) || char.IsAsciiDigit(character));

    private static string StaticNameStem(string stem) =>
        stem.EndsWith("rzel", StringComparison.Ordinal) ? stem[..^4] + "rl" : stem;

    private static bool MatchesNameGap(ReadOnlySpan<char> expected, ReadOnlySpan<char> observed)
    {
        var lines = 0;
        var hyphens = 0;
        var plain = true;
        for (var index = 0; index < observed.Length; index++)
        {
            var character = observed[index];
            if (character is '\r' or '\n' or '\u0085' or '\u2028')
            {
                if (character == '\r' && index + 1 < observed.Length && observed[index + 1] == '\n')
                    index++;
                if (++lines > 1)
                    return false;
            }
            else if (character is '\t' or '\v' or '\f' or '\u2029')
                return false;
            else if (character is '-' or '‐' or '‑')
                hyphens++;
            else if (!char.IsWhiteSpace(character))
                plain = false;
        }

        if (plain && hyphens <= 1 && !observed.IsEmpty && PlainNameGap().IsMatch(expected))
        {
            if (lines == 0 || hyphens == 0)
                return true;
            if (observed[0] is '-' or '‐' or '‑' && expected.Trim() is ['-' or '‐' or '‑'])
                return true;
        }

        // Preserve spacing around punctuation. A dot in a domain does not stand for a sentence-ending period.
        var expectedGap = NameSpacing().Replace(expected.ToString(), " ");
        var observedGap = NameSpacing().Replace(observed.ToString(), " ");
        return expectedGap.Equals(observedGap, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNamePart(string text, int index)
    {
        if (text[index] is '\u0027' or '’')
            return true;
        var category = WordCategory(text, index);
        return category == UnicodeCategory.Format || IsWordPart(category);
    }

    private static UnicodeCategory WordCategory(string text, int index) =>
        CharUnicodeInfo.GetUnicodeCategory(text, char.IsLowSurrogate(text[index]) ? index - 1 : index);

    private static bool IsWordPart(UnicodeCategory category) => category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
        or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private readonly record struct NameWord(string Raw, string Comparable, int Start, int End);

    private static void FindTaxIds(string text, KeyValuePair<string, string>[] rules, List<ConfidentialTextFinding> findings)
    {
        var ids = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, input) in rules)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (!PolishIds.IsValidNip(input))
                throw new ArgumentException($"Rule {id} requires a valid NIP (Polish tax ID).", nameof(rules));
            var digits = DigitsOnly(input);
            if (!ids.TryGetValue(digits, out var references)) ids.Add(digits, references = []);
            references.Add(id);
        }

        var kind = "nip";
        var found = new HashSet<(string Rule, int End)>();
        foreach (var match in Nip().MatchesWithRetry(text))
        {
            var token = match.Groups["nip"];
            if (!ids.TryGetValue(DigitsOnly(token.Value), out var references))
                continue;
            var start = token.Index;
            var end = token.Index + token.Length;
            if (token.ValueSpan.StartsWith("PL", StringComparison.OrdinalIgnoreCase) && !IsTaxCountryPrefix(text, start))
                while (!char.IsAsciiDigit(text[start]))
                    start++;
            foreach (var id in references)
                if (found.Add((id, end)))
                    findings.Add(new(id, kind, start, end - start));
        }
    }

    private static bool IsTaxCountryPrefix(string text, int index)
    {
        if (index > 0 && text[index - 1] is '.' or '@' or '/' or '\\')
            return false;
        var prior = text.AsSpan(0, index).TrimEnd(" \t\u00a0\u202f");
        return !prior.EndsWith("język:", StringComparison.OrdinalIgnoreCase)
            && !prior.EndsWith("je\u0328zyk:", StringComparison.OrdinalIgnoreCase)
            && !prior.EndsWith("jezyk:", StringComparison.OrdinalIgnoreCase)
            && !prior.EndsWith("language:", StringComparison.OrdinalIgnoreCase);
    }

    private static void FindAmounts(string text, KeyValuePair<string, decimal>[] rules, List<ConfidentialTextFinding> findings)
    {
        foreach (var (id, _) in rules)
            ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var previousCurrency = -1;
        foreach (var candidate in AnswerVerifier.AmountCandidates(text))
        {
            var index = candidate.Start;
            var (scale, end) = ReadScale(text, index + candidate.Text.Length);
            var suffix = text.AsSpan(end);
            var currencyAfter = CurrencyAfter().Match(text, end);
            // A currency after the first number does not justify rounding the next number.
            var currencyBefore = candidate.CurrencyStart >= 0 && candidate.CurrencyStart != previousCurrency;
            previousCurrency = currencyAfter.Success ? currencyAfter.Groups["currency"].Index : -1;
            if (suffix.TrimStart(" \u00a0\u202f").StartsWith("%", StringComparison.Ordinal)
                || (end < text.Length && IsWordPart(WordCategory(text, end)) && !currencyAfter.Success)
                || candidate.Value > decimal.MaxValue / scale)
                continue;

            var (signIndex, sign) = ReadSign(text, currencyBefore ? candidate.CurrencyStart : index);
            if (candidate.CurrencySign >= 0)
            {
                signIndex = candidate.CurrencySign;
                if (text[signIndex] == '−')
                    sign = AmountSign.Negative;
                else if (!currencyBefore)
                    sign = IsAttachedMinus(text, signIndex, index) ? AmountSign.Ambiguous : AmountSign.Positive;
                else
                    // "PLN-500" can mean a hyphenated notation or a negative amount.
                    sign = char.IsLetter(text[signIndex - 1]) ? AmountSign.Ambiguous : AmountSign.Negative;
            }

            var value = candidate.Value * scale;
            decimal? alternative = candidate.Alternative is { } alt && alt <= decimal.MaxValue / scale ? alt * scale : null;
            var roundingScale = scale > 1 || currencyAfter.Success || currencyBefore ? scale : 0m;
            foreach (var (id, protectedAmount) in rules)
            {
                var useMinus = sign == AmountSign.Negative || (sign == AmountSign.Ambiguous && protectedAmount < 0);
                var factor = useMinus ? -1m : 1m;
                if (MatchesAmount(protectedAmount, value * factor, roundingScale, candidate.DecimalPlaces)
                    || (alternative is { } other && MatchesAmount(protectedAmount, other * factor, roundingScale, candidate.AlternativeDecimalPlaces)))
                {
                    var start = useMinus ? signIndex : index;
                    findings.Add(new(id, "amount", start, end - start));
                }
            }
        }
    }

    private enum AmountSign { Positive, Negative, Ambiguous }

    /// <summary>"1000 zł -500 zł": a space before the hyphen and none after it is a minus rather than the range "1000 - 500".</summary>
    private static bool IsAttachedMinus(string text, int marker, int index) =>
        text[marker] == '-' && marker == index - 1 && marker > 0 && char.IsWhiteSpace(text[marker - 1]);

    private static (int Index, AmountSign Sign) ReadSign(string text, int index)
    {
        var marker = BeforeHorizontalSpace(text, index);
        if (marker < 0 || text[marker] is not ('-' or '−' or >= '‐' and <= '—'))
            return (index, AmountSign.Positive);
        if (text[marker] == '−')
            return (marker, AmountSign.Negative);
        if (marker > 0 && (IsNamePart(text, marker - 1) || text[marker - 1] is '%' or ')' or ']'))
            return (index, AmountSign.Positive);

        var prior = BeforeHorizontalSpace(text, marker);
        if (prior >= 0 && (char.IsDigit(text[prior]) || WordCategory(text, prior) == UnicodeCategory.CurrencySymbol))
            return IsAttachedMinus(text, marker, index) ? (marker, AmountSign.Ambiguous) : (index, AmountSign.Positive);

        // In a list, in a caption or after an abbreviation, a dash can set off the amount or be its sign.
        var ambiguous = marker < index - 1 || text[marker] != '-'
            || (prior >= 0 && (char.IsLetter(text[prior]) || text[prior] == '.'));
        return (marker, ambiguous ? AmountSign.Ambiguous : AmountSign.Negative);
    }

    private static int BeforeHorizontalSpace(string text, int index)
    {
        var prior = index - 1;
        while (prior >= 0 && text[prior] is ' ' or '\u00a0' or '\u202f')
            prior--;
        return prior;
    }

    private static bool MatchesAmount(decimal expected, decimal observed, decimal scale, int digits) =>
        expected == observed || (scale > 0 && observed != 0 && Math.Sign(expected) == Math.Sign(observed)
            && (decimal.Round(expected / scale, digits, MidpointRounding.AwayFromZero) == observed / scale
                || decimal.Round(expected / scale, digits, MidpointRounding.ToEven) == observed / scale));

    private static (decimal Scale, int End) ReadScale(string text, int start)
    {
        var match = FollowingScaleWord().Match(text, start);
        if (!match.Success)
            return (1, start);
        var unit = match.Groups["unit"];
        var letters = unit.ValueSpan;
        const int longestSupportedScale = 16; // With a margin for decomposed Polish characters.
        for (var length = Math.Min(letters.Length, longestSupportedScale); length > 0; length--)
        {
            if (length < letters.Length && !CurrencyAfter().IsMatch(letters[length..]))
                continue;
            var word = ComposedLetters.Join(letters[..length].ToString().Normalize()).ToLowerInvariant();
            var scale = word switch
            {
                "tys" or "tyś" or "tysiąc" or "tysiąca" or "tysiące" or "tysięcy" or "tysiącem" or "tysiącu"
                    or "tysiącowi" or "tysiącami" or "tysiącach" or "tysiącom" or "thousand" or "thousands" => 1_000m,
                "mln" or "milion" or "miliona" or "miliony" or "milionów" or "milionem" or "milionie"
                    or "milionowi" or "milionami" or "milionach" or "milionom" or "million" or "millions" => 1_000_000m,
                "mld" or "miliard" or "miliarda" or "miliardy" or "miliardów" or "miliardem" or "miliardzie"
                    or "miliardowi" or "miliardami" or "miliardach" or "miliardom" or "billion" or "billions" or "bn" => 1_000_000_000m,
                _ => 1m,
            };
            if (scale == 1)
                continue;
            var end = unit.Index + length;
            if (word is "tys" or "tyś" && end < text.Length && text[end] == '.')
                end++;
            return (scale, end);
        }
        return (1, start);
    }

    private static string CalculateVersion(string text, KeyValuePair<string, string>[] names,
        KeyValuePair<string, string>[] taxIds, KeyValuePair<string, decimal>[] amounts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteText(hash, "ziarno.confidential-text.v1");
        WriteText(hash, text);
        WriteRules(hash, names);
        WriteRules(hash, taxIds);
        WriteInt(hash, amounts.Length);
        foreach (var (id, amount) in amounts)
        {
            WriteText(hash, id);
            WriteText(hash, amount.ToString("G29", CultureInfo.InvariantCulture));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void WriteRules(IncrementalHash hash, KeyValuePair<string, string>[] rules)
    {
        WriteInt(hash, rules.Length);
        foreach (var (id, value) in rules)
        {
            WriteText(hash, id);
            WriteText(hash, value);
        }
    }

    private static void WriteText(IncrementalHash hash, string value)
    {
        var bytes = StrictUtf8.GetBytes(value);
        WriteInt(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void WriteInt(IncrementalHash hash, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static string DigitsOnly(string text) => new([.. text.Where(char.IsAsciiDigit)]);

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}\u00AD]+(?:['’][\p{L}\p{M}]+)*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Words();

    [GeneratedRegex(@"\A[\p{Zs}\r\n\u0085\u2028\-\u2010\u2011]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainNameGap();

    [GeneratedRegex(@"[\p{Zs}\r\n\u0085\u2028]+", RegexOptions.CultureInvariant)]
    private static partial Regex NameSpacing();

    [GeneratedRegex(@"(?<![\p{L}\p{M}\p{Nd}])(?=(?<nip>(?:PL[ \-\u00A0\u202F\u2010-\u2014\u2212]{0,4})?(?:[0-9][ .\-\r\n\u00A0\u202F\u2010-\u2014\u2212]{0,4}){9}[0-9](?![\p{L}\p{M}\p{Nd}])))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Nip();

    [GeneratedRegex(@"\G[ \u00A0\u202F]*(?<currency>" + AnswerVerifier.CurrencyExpression + @")(?![\p{L}\p{M}\p{Nd}])",
        RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyAfter();

    [GeneratedRegex(@"\G[ \u00A0\u202F]*(?<unit>[\p{L}\p{M}]+)(?![\p{L}\p{M}\p{Nd}])",
        RegexOptions.CultureInvariant)]
    private static partial Regex FollowingScaleWord();
}

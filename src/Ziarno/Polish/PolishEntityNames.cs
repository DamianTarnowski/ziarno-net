using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace Ziarno.Polish;

/// <summary>
/// Keys of entity names, shared by all entity graphs so that the same name gives the same key everywhere. A name becomes its words in lower
/// case without Polish diacritics, without legal forms and courtesy titles, with "x" treated as "ks" (Budomex = Budomeks), in alphabetical
/// order ("Kowalski Jan" = "Jan Kowalski").
/// </summary>
[Experimental(ZiarnoDiagnostics.RagGraph)]
public static partial class PolishEntityNames
{
    /// <summary>Key of an entity name (empty when the name consists only of legal forms and prepositions).</summary>
    public static string NameKey(string? name) => string.Join(" ", SignificantWords(name).Order(StringComparer.Ordinal));

    /// <summary>
    /// Name key independent of grammatical case: stems of the significant words (<see cref="PolishNames.Stem"/>) in alphabetical order, so
    /// "Bankowi Spółdzielczemu w Wilczym Dole" and "Bank Spółdzielczy w Wilczym Dole" give the same key. For companies, offices and things;
    /// not for people (the stems of "Jan Kowalski" and "Jana Kowalska" are equal).
    /// </summary>
    public static string StemKey(string? name) =>
        string.Join(" ", SignificantWords(name).Select(w => w.Any(char.IsAsciiDigit) ? w : PolishNames.Stem(w)).Order(StringComparer.Ordinal));

    /// <summary>Words of a name in lower case without Polish diacritics, "x" → "ks", without legal forms, prepositions and "pan/pani".</summary>
    public static IReadOnlyList<string> SignificantWords(string? name) =>
        [.. Words(name).Where(w => PolishNames.Terms(w).Count > 0)];

    /// <summary>Lowercase words without Polish diacritics, with "x" expanded to "ks".</summary>
    public static IReadOnlyList<string> Words(string? text) => [.. OriginalWords(text).Select(PolishNames.Fold)];

    /// <summary>Like <see cref="Words"/>, preserving Polish diacritics.</summary>
    internal static IEnumerable<string> OriginalWords(string? text) =>
        Splitter().Split((text ?? "").ToLowerInvariant()).Where(w => w.Length > 0).Select(w => w.Replace("x", "ks", StringComparison.Ordinal));

    /// <summary>Only the digits of a text.</summary>
    public static string Digits(string text) => new([.. text.Where(char.IsAsciiDigit)]);

    /// <summary>Number for comparison: letters and digits in upper case, without separators ("FV/12/2026" → "FV122026").</summary>
    public static string NumberKey(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Prefixes of the words of a name for preselecting candidates in a database (GIN index, "is contained by" operator): the first three
    /// letters of a word, or two for words of up to three letters ("Ola" and "Oli" → "ol"); numbers and acronyms in full. Inflection does not
    /// change the first three letters (Koło/Kole, Dół/Dole, Bank/Bankowi), so the prefixes of a name are contained in the
    /// <see cref="TextPrefixes"/> of a text that mentions it.
    /// </summary>
    public static IReadOnlyList<string> NamePrefixes(string? name) =>
        [.. SignificantWords(name).Select(Prefix).Distinct(StringComparer.Ordinal)];

    /// <summary>Prefixes of all words of a text in both lengths (2 and 3 letters); they match the <see cref="NamePrefixes"/> of an inflected name.</summary>
    public static IReadOnlyList<string> TextPrefixes(string? text)
    {
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var original in OriginalWords(text))
        {
            var word = PolishNames.Fold(original);
            if (word.Any(char.IsAsciiDigit) || word.Length <= 2)
            {
                prefixes.Add(word);
                continue;
            }

            prefixes.Add(word[..2]);
            prefixes.Add(word[..3]);

            // Include the nominative prefixes of Dąb, Olek and Ogień for Dębu, Olkiem and ognia.
            if (original.AsSpan(0, 3).Contains('ę'))
            {
                var nasal = PolishNames.Fold(original[..3].Replace('ę', 'ą'));
                prefixes.Add(nasal[..2]);
                prefixes.Add(nasal);
            }

            if (!PolishNames.IsVowel(word[1]) && !PolishNames.IsVowel(word[2]))
            {
                prefixes.Add(word[..2] + "e");
                prefixes.Add(word[..2] + "i");
            }
        }

        return [.. prefixes.Order(StringComparer.Ordinal)];
    }

    private static string Prefix(string word) => word.Any(char.IsAsciiDigit) || word.Length <= 2 ? word : word.Length == 3 ? word[..2] : word[..3];

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex Splitter();
}

/// <summary>
/// Text prepared for checking whether it mentions an entity (an inflected name, an identifier, a number). Name: every significant word of
/// the name occurs in the text exactly or in an inflected form (<see cref="PolishNames"/>: "Drukarni Orzeł", "Janowi Kowalskiemu"); names
/// with a single word shorter than 3 letters do not match (too many accidental hits). Identifiers are matched against separate pieces of
/// the text, not against all of its digits at once.
/// </summary>
[Experimental(ZiarnoDiagnostics.RagGraph)]
public sealed partial class PolishEntityMentions
{
    private readonly HashSet<string> _words;
    private readonly IReadOnlyList<NameTerm> _terms;
    private readonly List<string> _digitRuns;
    private readonly List<string> _landlines;
    private readonly HashSet<string> _codes;
    private readonly HashSet<string> _numbers;
    private readonly string _lower;

    public PolishEntityMentions(string? text)
    {
        text ??= "";
        _words = PolishEntityNames.Words(text).ToHashSet(StringComparer.Ordinal);

        // Inflection with the same "x" → "ks" replacement as in the keys ("w Budomexie" = "Budomeks").
        _terms = PolishNames.Terms(text.Replace("x", "ks", StringComparison.Ordinal).Replace("X", "KS", StringComparison.Ordinal));

        // Runs of digits with spaces and hyphens (NIP 534-951-82-14, phone +48 512 384 907) and numbers with letters, also joined with the
        // neighboring word ("VA 55821"); "W 2026 r. 105 szt. po 23 zł" must not give a single run of digits.
        _digitRuns = [.. DigitRun().Matches(text).Select(m => PolishEntityNames.Digits(m.Value))];
        _landlines = [.. Landline().Matches(text).Select(m => PolishEntityNames.Digits(m.Value))];
        var tokens = Token().Matches(text).Select(m => PolishEntityNames.NumberKey(m.Value)).Where(t => t.Length > 0).ToList();
        _codes = tokens.Concat(tokens.Zip(tokens.Skip(1), (a, b) => a + b)).ToHashSet(StringComparer.Ordinal);

        // Numbers for entity graphs: besides words and pairs, also triples of neighboring words (the case reference "V GRs 14/26") and runs of at
        // least 5 digits with dots (the pledge register entry "2.456.789"). A separate set, so that HasCode matching stays unchanged.
        _numbers = [.. _codes, .. tokens.Zip(tokens.Skip(1), tokens.Skip(2)).Select(t => t.First + t.Second + t.Third),
            .. _digitRuns.Where(d => d.Length >= 5)];
        _lower = text.ToLowerInvariant();
    }

    /// <summary>
    /// Numbers of the text for finding an entity by identifier (<see cref="PolishEntityNames.NumberKey"/> keys of words and of pairs and triples
    /// of neighboring words, and runs of at least 5 digits); only those containing a digit.
    /// </summary>
    public IReadOnlyCollection<string> Numbers => [.. _numbers.Where(n => n.Length >= 4 && n.Any(char.IsAsciiDigit))];

    /// <summary>Whether the text contains a number (a <see cref="PolishEntityNames.NumberKey"/> key or digits only); like <see cref="HasCode"/>, plus triples of words and runs of digits with dots.</summary>
    public bool HasNumber(string key) => key.Length >= 4 && _numbers.Contains(key);

    /// <summary>Whether the text mentions a name: every significant word of the name exactly or inflected; a name with a single word shorter than 3 letters never matches.</summary>
    public bool HasName(string? name)
    {
        // Keep the vowel change between Urząd and Urzędu visible until matching.
        var significant = PolishEntityNames.OriginalWords(name).Where(w => PolishNames.Terms(w).Count > 0).ToList();
        if (significant.Count == 0 || (significant.Count == 1 && significant[0].Length < 3))
        {
            return false;
        }

        return significant.All(w => _words.Contains(PolishNames.Fold(w)) || _terms.Any(t => !t.Exact && PolishNames.Matches(w, [t])));
    }

    /// <summary>Whether the text contains a run of digits (NIP, REGON, PESEL, KRS; at least 9 digits) as a separate run.</summary>
    public bool HasDigits(string key) => key.Length >= 9 && _digitRuns.Contains(key);

    /// <summary>Match a parenthesized area code or the last nine digits of a number.</summary>
    public bool HasPhone(string key) =>
        key.Length == 9 && (_landlines.Contains(key) || _digitRuns.Exists(d => d.Length >= 9 && d.EndsWith(key, StringComparison.Ordinal)));

    /// <summary>Match the entire lowercase address including the start of the local part and the end of the domain.</summary>
    public bool HasEmail(string key)
    {
        for (var at = key.Length > 3 ? _lower.IndexOf(key, StringComparison.Ordinal) : -1; at >= 0; at = _lower.IndexOf(key, at + 1, StringComparison.Ordinal))
        {
            var end = at + key.Length;
            if (!(Letter(at - 1) || (Sign(at - 1) && Letter(at - 2))) && !(Letter(end) || (Sign(end) && Letter(end + 1))))
            {
                return true;
            }
        }

        return false;

        bool Letter(int index) => index >= 0 && index < _lower.Length && char.IsLetterOrDigit(_lower[index]);
        bool Sign(int index) => index >= 0 && index < _lower.Length && _lower[index] is '.' or '_' or '-' or '+' or '%';
    }

    /// <summary>Number (a <see cref="PolishEntityNames.NumberKey"/> key, at least 4 characters) as one word or two neighboring words joined.</summary>
    public bool HasCode(string key) => key.Length >= 4 && _codes.Contains(key);

    // PDF and Word text can use nonbreaking spaces or an en dash between digits.
    private const string Separator = @"[ \u00A0\u202F\-\u2011\u2013.]?";

    /// <summary>A possible tax number, national ID or phone number with optional separators.</summary>
    [GeneratedRegex(@"\+?\d(?:" + Separator + @"\d)+")]
    private static partial Regex DigitRun();

    /// <summary>A landline with a parenthesized area code.</summary>
    [GeneratedRegex(@"\(\d{2}\)" + Separator + @"\d(?:" + Separator + @"\d){6}(?!\d)")]
    private static partial Regex Landline();

    /// <summary>A word or a number with connectors ("FV/12/2026", "VA-55821").</summary>
    [GeneratedRegex(@"[\p{L}\p{Nd}]+(?:[/\-][\p{L}\p{Nd}]+)*")]
    private static partial Regex Token();
}

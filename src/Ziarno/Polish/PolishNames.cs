using System.Text;
using System.Text.RegularExpressions;

namespace Ziarno.Polish;

/// <summary>One significant word of a query: a stem without its ending (matched from the start of a word) or a word compared exactly.</summary>
/// <param name="Text">The stem or the whole word, in lower case, without Polish diacritics.</param>
/// <param name="Exact">A number or an upper-case acronym ("BP", "PZU"); it must match character for character.</param>
/// <param name="Short">
/// For words of up to 4 letters, the form without final vowels, compared with short words of the name: "Oli", "Olą", "Ewie" → "ol", "ew"
/// (= "Ola", "Ewa"). Words of up to 3 letters do not match by prefix ("Ola" ≠ "Olaf").
/// </param>
public sealed record NameTerm(string Text, bool Exact, string? Short = null)
{
    /// <summary>
    /// <see cref="Text"/> with its „ę” kept; null when the query word has none. The name may have „ą” there ("Dębu" → Dąb), so the letter is not
    /// certain in a database filter.
    /// </summary>
    internal string? Nasal { get; init; }
}

/// <summary>Outcome of matching a name.</summary>
public enum NameMatchKind
{
    /// <summary>Nothing matches.</summary>
    None,

    /// <summary>Exactly one candidate; the tool can proceed.</summary>
    Unique,

    /// <summary>Several candidates; ask the user instead of choosing one.</summary>
    Ambiguous,
}

/// <summary>Result of <see cref="PolishNames.Find{T}"/>: the kind of match and the candidates (best match first when ambiguous).</summary>
public sealed record NameMatch<T>(NameMatchKind Kind, IReadOnlyList<T> Candidates)
{
    /// <summary>The only candidate, or <c>default</c>.</summary>
    public T? Single => Kind == NameMatchKind.Unique ? Candidates[0] : default;

    /// <summary>
    /// Tool result for the model: for a single candidate, its label; for several, a list with a request to ask the user; for none, a note that
    /// keeps the model from making up a record.
    /// </summary>
    public string Describe(Func<T, string> label, string query, int limit = 10) => Kind switch
    {
        NameMatchKind.Unique => label(Candidates[0]),
        NameMatchKind.Ambiguous =>
            (ZiarnoTexts.Polish
                ? $"„{query}” pasuje do kilku pozycji: {string.Join("; ", Candidates.Take(limit).Select(label))}"
                : $"'{query}' matches several items: {string.Join("; ", Candidates.Take(limit).Select(label))}")
            + (Candidates.Count > limit ? $" (i {Candidates.Count - limit} innych)" : "")
            + (ZiarnoTexts.Polish
                ? ". Zapytaj użytkownika, o którą chodzi — nie wybieraj sam."
                : ". Ask the user which one they mean; do not choose yourself."),
        _ => (ZiarnoTexts.Polish
            ? $"Nie znaleziono pozycji pasującej do „{query}”. Nie zgaduj — zapytaj użytkownika o dokładną nazwę albo identyfikator."
            : $"No item matching '{query}' was found. Do not guess; ask the user for the exact name or identifier."),
    };
}

/// <summary>
/// Matches names of companies, business partners, people and goods given in an inflected form and without Polish diacritics. Models
/// (especially gpt-6.1) pass a name to tools in the form used in the question ("faktura dla Hurtowni Testowej", "przelew do Kowalskiego",
/// "zamów u Kwiatów Oli"), while the database holds "Hurtownia Testowa sp. z o.o.", "Jan Kowalski", "Kwiaty Ola".
/// <list type="bullet">
/// <item>Every significant word of the query must match some word of the name: the stem from the START of the word ("mark" does not hit
/// "Kaczmarek"), in any order; numbers and upper-case acronyms match exactly ("Apteka 2" ≠ "Apteka 1", "BP" ≠ "IT").</item>
/// <item>Only whole words from the list are skipped (legal forms, prepositions), never prefixes ("Podatkowe" stays).</item>
/// <item>Inflection: case endings, consonant alternations ("Biedronce" → Biedronka, "Pradze" → Praga, "Piotrze" → Piotr), the fleeting e
/// ("Kaczmarka" → Kaczmarek), the softening "i" ("hurtowni" → hurtownia), short first names ("Oli" → Ola).</item>
/// </list>
/// The result is a list of candidates; a tool acts on its own only when there is exactly one, otherwise it asks the user
/// (<see cref="NameMatch{T}.Describe"/>).
/// </summary>
public static partial class PolishNames
{
    private const int MinStem = 3;

    // Case endings without Polish diacritics (after folding), longest first: adjectives, then nouns.
    private static readonly string[] Endings =
    [
        "owego", "owemu", "owych", "owymi", "owym", "owej", "iego", "iemu", "ymi", "imi", "ich", "ych", "iej", "iem", "ami", "ach",
        "owi", "ego", "emu", "ej", "em", "ym", "im", "om", "ow", "ia", "ie", "ii", "iu", "y", "i", "a", "u", "e", "o",
    ];

    // Company forms and abbreviations, without diacritics.
    private static readonly HashSet<string> LegalForms = new(StringComparer.Ordinal)
    {
        "sp", "z", "o", "oo", "s", "a", "j", "k", "sa", "spj", "spk", "ska", "psa", "zoo",
        "spolka", "spolki", "spolce", "spolke", "spolek", "spolkach",
        "jawna", "jawnej", "komandytowa", "komandytowej", "akcyjna", "akcyjnej", "cywilna", "cywilnej",
        "ograniczona", "ograniczonej", "odpowiedzialnoscia",
    };

    private static readonly HashSet<string> DefaultStopWords = new(LegalForms, StringComparer.Ordinal)
    {
        "firma", "firmy", "firmie", "firme", "dla", "do", "od", "w", "we", "na", "oraz", "i", "przez", "pod",
        "u", "ze", "the",

        // "dla Pana Jana Kowalskiego", "dla Pani Oli": a courtesy title is not part of the name.
        "pan", "pana", "panu", "panem", "pani", "pania", "panstwo", "panstwa", "panstwu",
    };

    // Derivational suffixes of surnames: "Nowak" is not "Nowakowski", "Kowal" is not "Kowalski", "Mazur" is not "Mazurek". A stem that
    // matches by prefix must not be the beginning of a different surname (a false hit is worse than no hit).
    private static readonly string[] DerivationalSuffixes =
        ["owski", "ewski", "owska", "ewska", "ski", "ska", "cki", "cka", "dzki", "dzka", "ek", "czyk", "owicz", "ewicz"];

    /// <summary>
    /// Significant words of a query: "Hurtowni Testowej sp. z o.o." → [hurtown, testow]. Empty when the query consists only of legal forms and
    /// prepositions. <paramref name="stopWords"/>: additional words to skip (e.g. "szt", "kg" for goods).
    /// </summary>
    public static IReadOnlyList<NameTerm> Terms(string? query, IEnumerable<string>? stopWords = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var extra = stopWords is null ? null : new HashSet<string>(stopWords.Select(Fold), StringComparer.Ordinal);
        var terms = new List<NameTerm>();
        var words = Words().Split(query).Where(w => w.Length > 0).ToList();

        // An uppercase phrase may contain inflected words. A single company name such as PGE S.A. keeps its acronym.
        // O and Z are prepositions before a name, but also occur in company suffixes such as sp. z o.o.
        var startsWithPreposition = words.Count == 2 && Fold(words[0]) is "o" or "z";
        var shouting = (startsWithPreposition || words.Count(w => !LegalForms.Contains(Fold(w))) > 1)
            && query.Any(char.IsLetter) && query.Where(char.IsLetter).All(char.IsUpper);
        foreach (var word in words)
        {
            var folded = Fold(word);
            if (DefaultStopWords.Contains(folded) || extra?.Contains(folded) == true)
            {
                continue;
            }

            var acronym = !shouting && word.Length is >= 2 and <= 5 && word.All(c => char.IsUpper(c) || char.IsDigit(c)) && word.Any(char.IsLetter);

            // Four-letter diminutives in the genitive ("Kasi", "Zosi", "Hani") get no form shortened by its vowels; otherwise "u Kasi" would hit
            // "Kasa". The stem keeps its "i", so "Kasia" matches.
            var softDiminutive = folded.Length == 4 && folded[^1] == 'i' && !IsVowel(folded[^2]);
            var shortWord = folded.Length <= 4 && folded.All(char.IsLetter) && !softDiminutive ? TrimVowels(folded) : null;
            NameTerm term = folded.Any(char.IsDigit) || acronym ? new(folded, Exact: true)
                : folded.Length <= 3 ? new(folded, Exact: false, shortWord)
                : softDiminutive ? new(folded, Exact: false)
                : new(Stem(folded), Exact: false, shortWord);
            if (!term.Exact && word.Contains('ę', StringComparison.OrdinalIgnoreCase))
            {
                term = term with { Nasal = string.Concat(term.Text.Zip(word.ToLowerInvariant(), (plain, original) => original == 'ę' ? 'ę' : plain)) };
            }

            if (!terms.Contains(term))
            {
                terms.Add(term);
            }
        }

        return terms;
    }

    /// <summary>Stem of a word: lower case without Polish diacritics, without the case ending and without the consonant that alternates in inflection.</summary>
    public static string Stem(string word)
    {
        var w = Fold(word);
        foreach (var ending in Endings)
        {
            if (w.Length - ending.Length >= MinStem && w.EndsWith(ending, StringComparison.Ordinal))
            {
                w = w[..^ending.Length];
                break;
            }
        }

        // Alternations before the dative/locative ending: Biedronka → Biedronce, Praga → Pradze, Piotr → Piotrze.
        if (w.Length - 2 >= MinStem && w.EndsWith("dz", StringComparison.Ordinal))
        {
            w = w[..^2];
        }
        else if (w.Length - 1 == MinStem && w.EndsWith("dz", StringComparison.Ordinal))
        {
            // Short stem: removing the whole "dz" would take too much, so d→dz goes back to "d": "Sądzie" → "sad" (Sąd), "Ładzie" → "lad".
            w = w[..^1];
        }
        else if (w.Length - 1 >= MinStem && w.EndsWith("rz", StringComparison.Ordinal))
        {
            w = w[..^1];
        }
        else if (w.Length - 1 >= MinStem + 1 && w[^1] == 'c')
        {
            w = w[..^1];
        }

        // The softening "i" at the end of a stem (hurtowni-a, hurtowni-ach, but hurtowni): one stem for all forms.
        return w.Length > MinStem && w[^1] == 'i' ? w[..^1] : w;
    }

    /// <summary>Whether a name satisfies all words of the query (in any order). A query without significant words matches nothing.</summary>
    public static bool Matches(string? name, IReadOnlyList<NameTerm> terms)
    {
        if (string.IsNullOrEmpty(name) || terms.Count == 0)
        {
            return false;
        }

        var words = NameWords(name);
        return terms.All(term => words.Exists(word => TermMatches(term, word)));
    }

    private static bool TermMatches(NameTerm term, NameWord word) =>
        WordMatches(term, word)
        || (!term.Exact && word.Alternation is { } alternation && WordMatches(term, word with { Text = alternation, Short = alternation.Length <= 4 }));

    // Full match: every significant word of the name is covered by some query term, by the same rule as in TermMatches (inflection,
    // alternations, fleeting e), so "do Urzędu Skarbowego" covers "Urząd Skarbowy" and "w Sądzie Rejonowym" covers "Sąd Rejonowy".
    private static bool Covers(string? name, IReadOnlyList<NameTerm> terms, HashSet<string>? stopWords) =>
        !string.IsNullOrEmpty(name)
        && NameWords(name).Where(w => !DefaultStopWords.Contains(w.Text) && stopWords?.Contains(w.Text) != true)
            .All(word => terms.Any(term => TermMatches(term, word)));

    /// <summary>
    /// Candidates for a name passed to a tool: one gives <see cref="NameMatchKind.Unique"/>; with several, the only one whose significant name
    /// words are all in the query wins ("Kwiaty Ola" over "Kwiaty Ola Bis"), otherwise <see cref="NameMatchKind.Ambiguous"/>.
    /// </summary>
    public static NameMatch<T> Find<T>(string? query, IEnumerable<T> candidates, Func<T, string?> name, IEnumerable<string>? stopWords = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(name);
        var stop = stopWords?.ToList();
        var terms = Terms(query, stop);
        if (terms.Count == 0)
        {
            return new NameMatch<T>(NameMatchKind.None, []);
        }

        var matching = candidates.Where(c => Matches(name(c), terms)).ToList();
        if (matching.Count <= 1)
        {
            return new NameMatch<T>(matching.Count == 0 ? NameMatchKind.None : NameMatchKind.Unique, matching);
        }

        // Full match: the name has no significant words beyond the query.
        var extra = stop is null ? null : new HashSet<string>(stop.Select(Fold), StringComparer.Ordinal);
        var complete = matching.Where(c => Covers(name(c), terms, extra)).ToList();
        return complete.Count == 1
            ? new NameMatch<T>(NameMatchKind.Unique, complete)
            : new NameMatch<T>(NameMatchKind.Ambiguous, [.. complete, .. matching.Except(complete)]);
    }

    /// <summary>
    /// Fragment for a preliminary database filter (e.g. <c>ILIKE '%…%'</c> on a column without Polish diacritics): the longest part of a stem that
    /// inflection does not change. It leaves out the last letters (fleeting e: "mark" → "mar" hits "Marek") and an „ę” of the query, which may be
    /// „ą” in the name ("Gołębia" → "gol" hits "Gołąb"). For a short word such as "Dębu" one letter remains, so such a filter lets many rows
    /// through. The same query typed without diacritics ("Debu") gives "deb", which does not hit "Dąb". Null when the query has no
    /// significant words. <see cref="Matches"/> checks the rest.
    /// </summary>
    public static string? Prefilter(IReadOnlyList<NameTerm> terms) =>
        terms.Select(Unchanging).Where(fragment => fragment.Length > 0).MaxBy(fragment => fragment.Length);

    private static string Unchanging(NameTerm term)
    {
        var text = term.Text;
        if (term.Exact)
        {
            return text;
        }

        var length = text.Length switch
        {
            > MinStem => Math.Max(MinStem, text.Length - 2),
            // The last two consonants can take a fleeting e, as in Olek and Olka.
            MinStem when !IsVowel(text[^1]) && !IsVowel(text[^2]) => MinStem - 1,
            _ when term.Short is { } shortForm => Math.Min(text.Length, shortForm.Length),
            _ => text.Length,
        };
        return (term.Nasal ?? text)[..length].Split('ę').MaxBy(part => part.Length)!;
    }

    /// <summary>Lower case without Polish diacritics (ą→a, ł→l, ż→z…), the way people type in a hurry.</summary>
    public static string Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
        {
            builder.Append(c switch
            {
                'ą' => 'a', 'ć' => 'c', 'ę' => 'e', 'ł' => 'l', 'ń' => 'n', 'ó' => 'o', 'ś' => 's', 'ź' => 'z', 'ż' => 'z',
                'ä' => 'a', 'ö' => 'o', 'ü' => 'u', 'é' => 'e', 'á' => 'a', 'í' => 'i', 'ú' => 'u', 'č' => 'c', 'š' => 's', 'ž' => 'z',
                _ => c,
            });
        }

        return builder.ToString();
    }

    /// <summary>Phone number key: digits only, the last 9 (without +48, spaces, hyphens and parentheses).</summary>
    public static string PhoneKey(string? text)
    {
        var digits = new string((text ?? "").Where(char.IsAsciiDigit).ToArray());
        return digits.Length > 9 ? digits[^9..] : digits;
    }

    // Alternation: a word of the name with "ą" replaced by "ę", an alternation in inflection: Urząd → Urzędu, Gołąb → Gołębia, Dąb → Dębu.
    private readonly record struct NameWord(string Text, bool Short, string? Alternation = null);

    private static List<NameWord> NameWords(string name)
    {
        var words = Words().Split(Fold(name)).Where(w => w.Length > 0).ToList();

        // Replacing one letter with another does not change the word split, so the words of both versions are at the same positions.
        var alternated = name.Contains('ą', StringComparison.OrdinalIgnoreCase)
            ? Words().Split(Fold(name.Replace('ą', 'ę').Replace('Ą', 'Ę'))).Where(w => w.Length > 0).ToList()
            : null;
        return [.. words.Select((w, i) => new NameWord(w, w.Length <= 4 && w.All(char.IsLetter),
            Plural(alternated is not null && i < alternated.Count && alternated[i] != w ? alternated[i] : null, w)))];
    }

    /// <summary>
    /// Plural of adjectival surnames and names: "Kowalscy" has the same stem as "Kowalski" (for Bracia Kowalscy), "Wysocy" the same as
    /// "Wysoki". The variant combines with the ą↔ę alternation when a word has both.
    /// </summary>
    private static string? Plural(string? alternation, string word)
    {
        var source = alternation ?? word;
        return source.Length >= 5 && source.EndsWith("cy", StringComparison.Ordinal) ? source[..^2] + "ki" : alternation;
    }

    private static bool WordMatches(NameTerm term, NameWord word)
    {
        if (term.Exact)
        {
            return word.Text == term.Text;
        }

        // "Oli"/"Olą"/"Olę" = "Ola", "Ewie" = "Ewa": short words are compared without final vowels, and only with short words.
        if (term.Short is { Length: >= 2 } shortForm && word.Short && TrimVowels(word.Text) == shortForm)
        {
            return true;
        }

        // A word that is short from the start (up to 3 letters) is not matched by prefix; a stem that became short only after its ending was cut
        // off ("Pradze" → "pra") does match by prefix (Praga).
        if (term.Short is not null && term.Text.Length <= 3)
        {
            // Match Olka to Olek as well.
            return word.Text == term.Text || (word.Text is [_, var middle, 'e', var last] && !IsVowel(middle) && !IsVowel(last) && word.Text[..2] + last == term.Text);
        }

        if (word.Text.StartsWith(term.Text, StringComparison.Ordinal))
        {
            var rest = word.Text.AsSpan(term.Text.Length);
            foreach (var suffix in DerivationalSuffixes)
            {
                if (rest.SequenceEqual(suffix))
                {
                    return false;
                }
            }

            return true;
        }

        // Fleeting e in the last syllable of a name: "Marek" has the stem "mark" (Marka, Markowi), "Kaczmarek" has "kaczmark"; after a softening
        // "i" it disappears together with it: "Stępień" → "stępń" (Stępnia), "Węgiel" → "węgl" (Węgla), "Szczygieł" → "szczygł".
        if (word.Text.Length >= 5 && word.Text[^2] == 'e' && word.Text[^3] == 'i' && !IsVowel(word.Text[^1])
            && (word.Text[..^3] + word.Text[^1]).StartsWith(term.Text, StringComparison.Ordinal))
        {
            return true;
        }

        return word.Text.Length >= 4 && word.Text[^2] == 'e' && !IsVowel(word.Text[^1])
            && (word.Text[..^2] + word.Text[^1]).StartsWith(term.Text, StringComparison.Ordinal);
    }

    private static string TrimVowels(string word)
    {
        var end = word.Length;
        while (end > 2 && IsVowel(word[end - 1]))
        {
            end--;
        }

        return word[..end];
    }

    internal static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex Words();
}

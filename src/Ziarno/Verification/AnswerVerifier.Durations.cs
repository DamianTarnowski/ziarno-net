using System.Text.RegularExpressions;

namespace Ziarno.Verification;

// Periods („7 dni”, „siedmiu dni”, „trzymiesięczny”, "a week") compared together with their unit. The value alone is not enough: the 7 of
// "Article 7" is in almost every document, so it would confirm a wrong period.
public static partial class AnswerVerifier
{
    /// <summary>A period from the text.</summary>
    /// <param name="Months">The base unit is a month (months, quarters, years); otherwise a minute (minutes, hours, days, weeks).</param>
    /// <param name="Size">Length of the unit from the text in the base unit.</param>
    /// <param name="Written">The number as written in the text (7 of "7 weeks"); null for a period without a written number ("within a month").</param>
    /// <param name="Span">Place in the text, including the unit.</param>
    /// <param name="Number">Start of a number written in digits; −1 when it is written as a word or implied.</param>
    /// <param name="Alternative">Second possible value of the notation („1.250 godzin” is 1250 or 1.25).</param>
    private readonly record struct Duration(bool Months, decimal Size, decimal? Written, Span Span, int Number = -1, decimal? Alternative = null)
    {
        public decimal Amount => (Written ?? 1m) * Size;

        public bool SameAs(Duration other) =>
            Months == other.Months && (Amount == other.Amount || Alternative * Size == other.Amount || Amount == other.Alternative * other.Size);

        /// <summary>
        /// Range of lengths in days that round to this period: "about 1500 hours" is 1450–1550 hours. Between days and months the tolerance
        /// is 5%: "about a month" against "30 days".
        /// </summary>
        public (decimal From, decimal To) RoundedDays(bool months)
        {
            var value = Alternative ?? Written ?? 1m;
            var days = value * DaysIn(Months, Size);
            if (months != Months || value == 0)
            {
                return (days * 0.95m, days * 1.05m);
            }

            var step = 1m;
            while (step > 0.0001m && decimal.Truncate(value / step) * step != value)
            {
                step /= 10;
            }

            while (step < LongestDuration && decimal.Truncate(value / (step * 10)) * step * 10 == value)
            {
                step *= 10;
            }

            var half = step / 2 * DaysIn(Months, Size);
            return (days - half, days + half);
        }

        public decimal InDays => (Written ?? 1m) * DaysIn(Months, Size);
    }

    private const decimal MinutesInDay = 1440m;
    private static decimal DaysIn(bool months, decimal size) => months ? size * 365.25m / 12 : size / MinutesInDay;

    private const decimal LongestDuration = 10_000_000m;   // a longer "period" is an account number or another string of digits

    /// <summary>
    /// Periods in the text; <paramref name="numbers"/> are the numbers of the same text, so that digits are read the same way as elsewhere. In a
    /// source (<paramref name="source"/>) a unit alone is a period too when it speaks of a length: "within a month", „roczna gwarancja”.
    /// </summary>
    private static List<Duration> DurationsIn(string text, List<NumberToken> numbers, bool source)
    {
        var result = new List<Duration>();
        Dictionary<int, NumberToken>? byEnd = null;
        foreach (Match unit in DurationUnit().Matches(text))
        {
            if (UnitOf(unit) is not { } scale)
            {
                continue;
            }

            var end = unit.Index + unit.Length;
            var spaced = unit.Index > 0 && char.IsWhiteSpace(text[unit.Index - 1]);
            if (unit.Groups["adj"].Success && spaced && CountedAdjective().IsMatch(unit.Value))
            {
                continue;   // „3 miesięczne raty” are three instalments, not three months; „14 dniowy termin” is a period
            }

            if (byEnd is null)
            {
                byEnd = [];
                foreach (var n in numbers)
                {
                    byEnd.TryAdd(n.Start + n.Span.Length, n);
                    byEnd.TryAdd(n.Start + n.Text.Length, n);   // „2 tys. godzin”
                }
            }

            if (NumberBefore(text, unit.Index, byEnd, words: true) is not { } number)
            {
                if (source && SingleUnit(text, unit))
                {
                    result.Add(new(scale.Months, scale.Size, null, new Span(unit.Index, unit.Length)));
                }

                continue;
            }

            // „W 3 roku”, „do 5 dnia miesiąca”: an ordinal, not a length. „Art. 7 dni robocze…” is the number of a provision.
            if ((unit.Groups["one"].Success && number.Value >= 2 && decimal.Truncate(number.Value) == number.Value)
                || number.Value > LongestDuration || DirectReference().IsMatch(Before(text, number.Start)))
            {
                continue;
            }

            Add(number);
            var english = EnglishUnit().IsMatch(unit.Value);
            for (var i = 0; i < 4 && RangeStart(text, number.Start) is { } link; i++)
            {
                if (NumberBefore(text, link.Position, byEnd, words: false) is not { } first
                    || first.Value > LongestDuration || first.Percent
                    || (link.Comma && i == 0)                                      // "in 2025, 14 days"; "7, 14 or 21 days" has "or" first
                    || (link.To && !english)                                       // in Polish „to” means "is": „wariant 2 to 14 dni”
                    || (link.Ascending && first.Value >= number.Value)
                    || (first.Number >= 0 && first.Value is >= 1900 and <= 2100)
                    || NumberedThing().IsMatch(Before(text, first.Start)) || ReferenceBefore().IsMatch(Before(text, first.Start)))
                {
                    break;
                }

                number = first;
                Add(number);
            }

            void Add(NumberInText n) =>
                result.Add(new(scale.Months, scale.Size, n.Value, new Span(n.Start, end - n.Start), n.Number, n.Alternative > LongestDuration ? null : n.Alternative));
        }

        foreach (Match joined in JoinedDuration().Matches(text))
        {
            var span = new Span(joined.Index, joined.Length);
            if (joined.Groups["half"].Success)
            {
                // „W I półroczu 2026 r.” is a place in the calendar, not a length.
                if (!CalendarPartBefore().IsMatch(Before(text, joined.Index)) && !YearAfter().IsMatch(text.AsSpan(joined.Index + joined.Length)))
                {
                    result.Add(new(true, 6m, null, span));
                }

                continue;
            }

            var (months, size) = joined.Groups["u"].Value.ToLowerInvariant() switch
            {
                ['d', ..] => (false, MinutesInDay),
                ['t', ..] => (false, 7 * MinutesInDay),
                ['g', ..] => (false, 60m),
                ['m', 'i', 'n', ..] => (false, 1m),
                ['k', ..] => (true, 3m),
                ['l' or 'r', ..] => (true, 12m),
                _ => (true, 1m),
            };
            result.Add(new(months, size, JoinedNumbers[joined.Groups["n"].Value.ToLowerInvariant()], span));
        }

        return result;
    }

    private static (bool Months, decimal Size)? UnitOf(Match unit) =>
        unit.Groups["day"].Success ? (false, MinutesInDay)
        : unit.Groups["week"].Success ? (false, 7 * MinutesInDay)
        : unit.Groups["month"].Success ? (true, 1m)
        : unit.Groups["quarter"].Success ? (true, 3m)
        : unit.Groups["year"].Success ? (true, 12m)
        : unit.Groups["hour"].Success ? (false, 60m)
        : unit.Groups["minute"].Success ? (false, 1m)
        : null;

    /// <summary>
    /// Whether a unit without a number means one period: "within a year", „na miesiąc przed terminem”, „z miesięcznym wypowiedzeniem”. „Z dnia
    /// 10 marca”, "in the year 2025", "once a week" and "the second quarter" are not lengths.
    /// </summary>
    private static bool SingleUnit(string text, Match unit)
    {
        var before = Before(text, unit.Index);
        var after = text.AsSpan(unit.Index + unit.Length);
        if (unit.Groups["adj"].Success)
        {
            return !unit.Groups["day"].Success && !unit.Value.StartsWith("letni", StringComparison.OrdinalIgnoreCase) && LastingThing().IsMatch(after);
        }

        // „W terminie do dnia wejścia w życie” gives a date, while „w terminie do miesiąca” gives a length.
        return (unit.Groups["one"].Success || unit.Groups["any"].Success) && !DigitAfter().IsMatch(after)
            && !(unit.Groups["day"].Success && before.TrimEnd().EndsWith(" do", StringComparison.OrdinalIgnoreCase))
            && (SingleBefore().IsMatch(before)
                || (!unit.Groups["day"].Success && (SingleLongerBefore().IsMatch(before) || SingleAfter().IsMatch(after))));
    }

    private static ReadOnlySpan<char> Before(string text, int position) => text.AsSpan(Math.Max(0, position - 40), Math.Min(40, position));

    /// <summary>The number before a unit. <c>Number</c> is the start of the digits, −1 when it is written in words only.</summary>
    private readonly record struct NumberInText(decimal Value, int Start, int Number = -1, decimal? Alternative = null, bool Percent = false);

    /// <summary>
    /// The number right before the position, in digits or words. It skips „(siedem)” of „7 (siedem) dni” and, with <paramref name="words"/>, also
    /// the words of "7 consecutive business days".
    /// </summary>
    private static NumberInText? NumberBefore(string text, int position, Dictionary<int, NumberToken> byEnd, bool words)
    {
        position = SkipBack(text, position);
        if (position > 0 && text[position - 1] == ')')
        {
            var open = text.LastIndexOf('(', position - 1, Math.Min(position, 80));
            if (open < 0)
            {
                return null;
            }

            // "seven (7) days". „(ust. 2) dni robocze” and „(poz. 5) dni” do not give a length.
            var outside = SkipBack(text, open);
            if (byEnd.TryGetValue(SkipBack(text, position - 1), out var inside) && inside.Start > open
                && text.AsSpan(open + 1, inside.Start - open - 1).IsWhiteSpace())
            {
                return FromToken(inside) with { Start = Read(outside)?.Start ?? inside.Start };
            }

            if (!SaidInWords(text[(open + 1)..(position - 1)]))
            {
                return null;
            }

            position = outside;
        }

        for (var skipped = 0; ; skipped++)
        {
            if (Read(position) is { } number)
            {
                return number;
            }

            var word = WordStart(text, position);
            if (word == position)
            {
                return null;
            }

            // „7-miu dni”, „30-stu dni” (a number with a grammatical ending).
            if (word > 0 && text[word - 1] == '-' && position - word <= 4 && byEnd.TryGetValue(word - 1, out var suffixed))
            {
                return FromToken(suffixed);
            }

            if (!words || skipped == 6 || !BetweenNumberAndUnit().IsMatch(text.AsSpan(word, position - word)))
            {
                return null;
            }

            position = SkipBack(text, word);
        }

        NumberInText? Read(int end)
        {
            if (byEnd.TryGetValue(end, out var digits))
            {
                return FromToken(digits);
            }

            if (WordsBefore(text, end) is not { } spoken)
            {
                return null;
            }

            // "two and a half years", „2 i pół roku”.
            if (spoken.Value == 0.5m && AndBefore().Match(text, Math.Max(0, spoken.Start - 12), Math.Min(12, spoken.Start)) is { Success: true } and
                && Read(and.Index) is { } whole)
            {
                return whole with { Value = whole.Value + 0.5m, Alternative = null };
            }

            return spoken;
        }

        static NumberInText FromToken(NumberToken token) => new(token.Value, token.Start, token.Start, token.Alternative, token.Percent);
    }

    /// <summary>A numeral in words that ends here: „siedmiu”, „dwudziestu jeden”, „stu osiemdziesięciu”, "one hundred and twenty".</summary>
    private static NumberInText? WordsBefore(string text, int end)
    {
        var (total, start, hundred) = (0m, -1, false);
        for (var position = end; ;)
        {
            var from = WordStart(text, position);
            var word = text[from..position].ToLowerInvariant();
            if (hundred && NumberWords.TryGetValue(word, out var hundreds) && hundreds is >= 1 and < 10)
            {
                return new(total + (100 * hundreds), from);
            }

            if (hundred)
            {
                return new(total + 100, start);   // "a hundred days"
            }

            if (word == "hundred" && total < 100)
            {
                (hundred, start) = (true, from);
            }
            else if (word == "and" && start >= 0 && text.AsSpan(0, SkipBack(text, from)).EndsWith("hundred", StringComparison.OrdinalIgnoreCase))
            {
            }
            else if (NumberWords.TryGetValue(word, out var value)
                && (start < 0 || (value is >= 20 and < 100 && total is >= 1 and < 10) || (value >= 100 && total is >= 1 and < 100)))
            {
                (total, start) = (total + value, from);
                if (value is 0.5m or 1.5m)
                {
                    return new(total, start);
                }
            }
            else
            {
                return start < 0 || ThousandWord().IsMatch(word) ? null : new(total, start);
            }

            position = SkipBack(text, from);
        }
    }

    /// <summary>The parentheses repeat the number in words: "(seven)", „(słownie: trzydzieści)”, „(sto dwadzieścia)”.</summary>
    private static bool SaidInWords(string inside) =>
        Words().Matches(inside).Any(w => NumberWords.ContainsKey(w.Value.ToLowerInvariant()) || w.Value.StartsWith("słown", StringComparison.OrdinalIgnoreCase));

    /// <summary>The link of a range or a list before a number ("3–5 days", "7 or 14 days") and the place where the previous number ends.</summary>
    private static (int Position, bool Comma, bool To, bool Ascending)? RangeStart(string text, int position)
    {
        var from = Math.Max(0, position - 20);
        if (RangeLinkBefore().Match(text, from, position - from) is not { Success: true } match)
        {
            return null;
        }

        var link = match.Groups["link"].Value.ToLowerInvariant();
        return (match.Index, link == ",", link == "to", link is "to" or "do" or ['-' or '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014']);
    }

    /// <summary>
    /// Moves the position back before the hyphen of "7-day", spaces and Markdown emphasis. A line end only when the same sentence goes on:
    /// „14\ndni”, but not „Załącznik nr 7\nDni wolne…” or „3\n- dni robocze”.
    /// </summary>
    private static int SkipBack(string text, int position)
    {
        var start = position;
        if (position > 0 && text[position - 1] is '-' or '\u2010' or '\u2011')
        {
            position--;
        }

        var wrapped = start < text.Length && char.IsUpper(text[start]);
        while (position > 0)
        {
            var c = text[position - 1];
            if (c == '\n')
            {
                if (wrapped || text.AsSpan(position, start - position).TrimStart() is ['*' or '_', ' ', ..])
                {
                    break;
                }

                wrapped = true;
            }
            else if (!char.IsWhiteSpace(c) && c is not ('*' or '_'))
            {
                break;
            }

            position--;
        }

        return position;
    }

    private static int WordStart(string text, int position)
    {
        while (position > 0 && char.IsLetter(text[position - 1]))
        {
            position--;
        }

        return position;
    }

    private sealed partial class SourceText
    {
        private List<Duration>? _durations;
        private HashSet<int>? _durationNumbers;
        private Dictionary<(bool Months, decimal Amount), List<int>>? _byAmount;
        private (decimal Days, int Index)[]? _byLength;
        private ILookup<decimal, NumberToken>? _byValue;
        private NumberToken[]? _sorted;
        private Dictionary<int, int>? _tableHeaders;
        private readonly Dictionary<(Duration Duration, bool Rounded, bool Negative), Span?> _foundDurations = [];

        /// <summary>
        /// A matching period of the source or, when there is none, a number without a unit that may be one: a table cell, a JSON field,
        /// "Term (days): 7". <paramref name="rounded"/> means that the answer gives the period approximately; <paramref name="positive"/> tells
        /// whether it gives it as positive, so that "-14 days" of the source does not match.
        /// </summary>
        public Span? Find(Duration duration, bool rounded, Func<bool> positive, Func<Span, bool>? allowed)
        {
            return Remembered(negative: false) ?? (Remembered(negative: true) is { } minus && !positive() ? minus : null);

            // The same period in thousands of answer lines is searched for once.
            Span? Remembered(bool negative)
            {
                if (allowed is not null)
                {
                    return Search(duration, rounded, negative, allowed);
                }

                var key = (duration with { Span = default, Number = 0 }, rounded, negative);
                if (!_foundDurations.TryGetValue(key, out var found))
                {
                    _foundDurations[key] = found = Search(duration, rounded, negative, null);
                }

                return found;
            }
        }

        private Span? Search(Duration duration, bool rounded, bool negative, Func<Span, bool>? allowed)
        {
            _durations ??= DurationsIn(_values, Tokens, source: true);
            foreach (var own in (rounded ? RoundedDurations() : SameDurations()).Order().Select(i => _durations[i]))
            {
                if ((allowed is null || allowed(own.Span)) && (own.Number >= 0 && IsNegative(own.Span with { Start = own.Number })) == negative)
                {
                    return own.Span;
                }
            }

            _durationNumbers ??= [.. _durations.Select(d => d.Number)];
            foreach (var token in rounded ? RoundedNumbers() : SameNumbers())
            {
                if (!_durationNumbers.Contains(token.Start) && (allowed is null || allowed(token.Span))
                    && MayBeDuration(token) && LabelMatches(token) && IsNegative(token.Span) == negative)
                {
                    return token.Span;
                }
            }

            return null;

            bool Matches(Duration own) => duration.SameAs(own) || (rounded && duration.RoundedDays(own.Months) is var (from, to) && own.InDays >= from && own.InDays <= to);

            IEnumerable<int> SameDurations()
            {
                if (_byAmount is null)
                {
                    _byAmount = [];
                    for (var i = 0; i < _durations!.Count; i++)
                    {
                        var own = _durations[i];
                        AddTo(own.Amount, i);
                        if (own.Alternative is { } alternative)
                        {
                            AddTo(alternative * own.Size, i);
                        }

                        void AddTo(decimal amount, int index)
                        {
                            if (!_byAmount.TryGetValue((own.Months, amount), out var list))
                            {
                                _byAmount[(own.Months, amount)] = list = [];
                            }

                            list.Add(index);
                        }
                    }
                }

                return Amounts().SelectMany(a => _byAmount.GetValueOrDefault((duration.Months, a)) ?? []);
            }

            IEnumerable<int> RoundedDurations()
            {
                _byLength ??= [.. _durations!.Select((d, i) => (d.InDays, i)).Order()];
                return Ranges().SelectMany(r => Between(_byLength, b => b.Days, r.From, r.To).Where(b => _durations![b.Index].Months == r.Months)).Select(b => b.Index);
            }

            (bool Months, decimal From, decimal To)[] Ranges()
            {
                var (minutes, months) = (duration.RoundedDays(months: false), duration.RoundedDays(months: true));
                return [(false, minutes.From, minutes.To), (true, months.From, months.To)];
            }

            decimal[] Amounts() => duration.Alternative is { } alternative ? [duration.Amount, alternative * duration.Size] : [duration.Amount];

            // Numbers that give this period in one of the units: 14 for "2 weeks" from a column in days.
            IEnumerable<NumberToken> SameNumbers()
            {
                _byValue ??= Tokens.ToLookup(t => t.Value);
                return Amounts().SelectMany(a => UnitSizes.Where(u => u.Months == duration.Months).Select(u => a / u.Size)).Distinct().SelectMany(v => _byValue[v]);
            }

            IEnumerable<NumberToken> RoundedNumbers()
            {
                _sorted ??= [.. Tokens.Where(t => t.Value is >= 0 and <= LongestDuration).OrderBy(t => t.Value)];
                return Ranges().SelectMany(r => UnitSizes.Where(u => u.Months == r.Months).Select(u => (r.From, r.To, Days: DaysIn(u.Months, u.Size))))
                    .SelectMany(r => Between(_sorted, t => t.Value, r.From / r.Days, r.To / r.Days));
            }

            // The unit in the label decides: "termDays: 7" is not 7 months. Without one the same number is enough, but the label must speak of time
            // ("Notice period: 14"), because "Message 2" and "Row 2" are in most documents. The name of a JSON field may say nothing ("value").
            bool LabelMatches(NumberToken token)
            {
                var (name, field) = Label(token.Start);
                var label = FieldWords(name).Replace('_', ' ').Replace('-', ' ');
                var units = DurationUnit().Matches(label).Where(u => !NumberAtEnd().IsMatch(label.AsSpan(0, u.Index))).Select(UnitOf).OfType<(bool Months, decimal Size)>().ToList();
                return units.Count > 0
                    ? units.Exists(u => Matches(new(u.Months, u.Size, token.Value, token.Span)))
                    : (field ? !OtherQuantity().IsMatch(label) : label.Length == 0 || TimeWord().IsMatch(label) || ForeignUnitAtStart().IsMatch(AfterNumber(token)))
                        && Matches(new(duration.Months, duration.Size, token.Value, token.Span));
            }
        }

        /// <summary>Elements of a sorted array with a value in the given range.</summary>
        private static IEnumerable<T> Between<T>(T[] sorted, Func<T, decimal> value, decimal from, decimal to)
        {
            var (low, high) = (0, sorted.Length);
            while (low < high)
            {
                var middle = (low + high) / 2;
                (low, high) = value(sorted[middle]) < from ? (middle + 1, high) : (low, middle);
            }

            for (; low < sorted.Length && value(sorted[low]) <= to; low++)
            {
                yield return sorted[low];
            }
        }

        /// <summary>
        /// Whether the number may be a period although no unit stands next to it. The number of a provision, item or page, a case number ("14/26")
        /// and a number with another unit or a noun ("14 pieces") are not.
        /// </summary>
        private bool MayBeDuration(NumberToken number)
        {
            var after = _values.AsSpan(number.Start + number.Span.Length);
            if (number.Percent || HasUnit(_values, number) || number.DecimalPlaces > 0 || ReferenceBefore().IsMatch(Before(_values, number.Start)))
            {
                return false;
            }

            // "7. The buyer…", "7) list of persons", also inside a line: "…of the contract. 2. If the consumer…".
            if (after is ['/', >= '0' and <= '9', ..] || (number.Start > 1 && _values[number.Start - 1] == '/' && char.IsDigit(_values[number.Start - 2])))
            {
                return false;
            }

            if (after is ['.' or ')', ..] && _values.AsSpan(0, number.Start).TrimEnd(" \t\u00A0>#*(") is [] or [.., '\n' or '\r' or '.' or ';'])
            {
                return false;
            }

            var next = AfterNumber(number);
            return next.IsEmpty || (char.IsLetter(next[0])
                ? ForeignUnitAtStart().IsMatch(next)
                : number.Value > 10 || next[0] != ')' || number.Start == 0 || _values[number.Start - 1] is not ('(' or ' '));
        }

        private ReadOnlySpan<char> AfterNumber(NumberToken number) => _values.AsSpan(number.Start + number.Span.Length).TrimStart(" \u00A0\u202F*_-");

        /// <summary>
        /// Label of the number: a JSON key (<c>Field</c>), the column header with the beginning of the table row, the beginning of the sentence
        /// ("Payment term (days):") or, when the number stands alone in its line, the line above. Empty when nothing precedes the number.
        /// </summary>
        private (string Name, bool Field) Label(int position)
        {
            var from = Math.Max(0, position - 120);
            if (JsonKey().Match(Text, from, position - from) is { Success: true } key)
            {
                return (key.Groups["key"].Value, true);
            }

            var line = _values.LastIndexOf('\n', Math.Max(0, position - 1)) + 1;
            var row = _values.AsSpan(line, position - line);
            if (row.Contains('|') && row.TrimStart() is not ['{' or '[', ..])
            {
                var column = row.Count('|');
                return ($"{Cell(HeaderLine(line), column)} {(column > 0 ? Cell(line, 0) : "")} {(column > 1 ? Cell(line, 1) : "")}", false);
            }

            var sentence = _values.AsSpan(Math.Max(line, from), position - Math.Max(line, from));
            if (sentence.Trim(" \t*_").IsEmpty)
            {
                var above = _values.AsSpan(from, line > from ? line - from : 0).TrimEnd();
                return (above[(above.LastIndexOf('\n') + 1)..].ToString(), false);
            }

            return (sentence[(sentence.LastIndexOfAny(".;,{}|") + 1)..].ToString() is { } own && !string.IsNullOrWhiteSpace(own) ? own : "?", false);

            string Cell(int start, int column)
            {
                var end = _values.IndexOf('\n', start);
                var cells = _values.Substring(start, Math.Min((end < 0 ? _values.Length : end) - start, 4000)).Split('|');
                return column < cells.Length ? cells[column] : "";
            }
        }

        /// <summary>Start of the first line of the table that the line belongs to.</summary>
        private int HeaderLine(int line)
        {
            _tableHeaders ??= [];
            var visited = new List<int>();
            var current = line;
            while (!_tableHeaders.ContainsKey(current))
            {
                visited.Add(current);
                var previous = current < 2 ? -1 : _values.LastIndexOf('\n', current - 2) + 1;
                if (previous < 0 || !_values.AsSpan(previous, current - previous).Contains('|'))
                {
                    _tableHeaders[current] = current;
                    break;
                }

                current = previous;
            }

            var header = _tableHeaders[current];
            foreach (var row in visited)
            {
                _tableHeaders[row] = header;
            }

            return header;
        }
    }

    private static readonly (bool Months, decimal Size)[] UnitSizes =
        [(false, 1m), (false, 60m), (false, MinutesInDay), (false, 7 * MinutesInDay), (true, 1m), (true, 3m), (true, 12m)];

    private static readonly Dictionary<string, decimal> JoinedNumbers = new(StringComparer.Ordinal)
    {
        ["półtora"] = 1.5m, ["jedno"] = 1, ["dwu"] = 2, ["trzy"] = 3, ["cztero"] = 4, ["pięcio"] = 5, ["sześcio"] = 6, ["siedmio"] = 7, ["ośmio"] = 8, ["dziewięcio"] = 9,
        ["dziesięcio"] = 10, ["jedenasto"] = 11, ["dwunasto"] = 12, ["trzynasto"] = 13, ["czternasto"] = 14, ["piętnasto"] = 15, ["szesnasto"] = 16, ["osiemnasto"] = 18,
        ["dwudziesto"] = 20, ["dwudziestocztero"] = 24, ["trzydziesto"] = 30, ["czterdziesto"] = 40, ["czterdziestoośmio"] = 48, ["sześćdziesięcio"] = 60, ["dziewięćdziesięcio"] = 90,
    };

    private static readonly Dictionary<string, decimal> NumberWords = WordsOf(
        (0.5m, "pół"), (1.5m, "półtora półtorej"),
        (1, "jeden jedna jedno jednego jednej jednym jedną jednemu one"), (2, "dwa dwie dwóch dwu dwoma dwiema dwóm two"),
        (3, "trzy trzech trzem trzema three"), (4, "cztery czterech czterem czterema four"), (5, "pięć pięciu pięcioma five"),
        (6, "sześć sześciu sześcioma six"), (7, "siedem siedmiu siedmioma seven"), (8, "osiem ośmiu ośmioma eight"),
        (9, "dziewięć dziewięciu dziewięcioma nine"), (10, "dziesięć dziesięciu dziesięcioma ten"), (11, "jedenaście jedenastu eleven"),
        (12, "dwanaście dwunastu twelve"), (13, "trzynaście trzynastu thirteen"), (14, "czternaście czternastu fourteen"),
        (15, "piętnaście piętnastu fifteen"), (16, "szesnaście szesnastu sixteen"), (17, "siedemnaście siedemnastu seventeen"),
        (18, "osiemnaście osiemnastu eighteen"), (19, "dziewiętnaście dziewiętnastu nineteen"), (20, "dwadzieścia dwudziestu twenty"),
        (30, "trzydzieści trzydziestu thirty"), (40, "czterdzieści czterdziestu forty"), (50, "pięćdziesiąt pięćdziesięciu fifty"),
        (60, "sześćdziesiąt sześćdziesięciu sixty"), (70, "siedemdziesiąt siedemdziesięciu seventy"), (80, "osiemdziesiąt osiemdziesięciu eighty"),
        (90, "dziewięćdziesiąt dziewięćdziesięciu ninety"), (100, "sto stu"), (200, "dwieście dwustu"), (300, "trzysta trzystu"),
        (400, "czterysta czterystu"), (500, "pięćset pięciuset"), (600, "sześćset sześciuset"), (700, "siedemset siedmiuset"),
        (800, "osiemset ośmiuset"), (900, "dziewięćset dziewięciuset"));

    private static Dictionary<string, decimal> WordsOf(params (decimal Value, string Forms)[] rows) =>
        rows.SelectMany(r => r.Forms.Split(' ').Select(form => (form, r.Value))).ToDictionary(p => p.form, p => p.Value, StringComparer.Ordinal);

    // "one": a singular form that means an ordinal after a number of 2 or more („w 3 roku”); "any": a form that means a length after every
    // number („2 doby”, "7-day"); "adj": an adjective („7-dniowy”). "1H 2025" is a half-year, so only a lowercase "h" counts.
    [GeneratedRegex(@"(?<!\p{L})(?:(?<day>dni(?:ach|ami|om)?|(?<one>dzień|dnia|dniu|dniem|dob(?:a|ę|ą|ie))|(?<any>doby)|dób|(?<adj>(?:dniow|dobow)\p{Ll}+)|(?<any>day)|days)"
        + @"|(?<week>tygodni(?:e|ach|ami|om)?|(?<one>tydzień|tygodni(?:a|u|em))|(?<=\d[ \u00A0\u202F]?)tyg|(?<adj>tygodniow\p{Ll}+)|(?<any>week)|weeks)"
        + @"|(?<month>miesi(?:ące|ęcy|ącach|ącami|ącom)|(?<one>miesiąc(?:a|u|em)?)|(?<=\d[ \u00A0\u202F]?)(?:mies|m-c[eya]?)|(?<adj>miesięczn\p{Ll}+)|(?<any>month)|months)"
        + @"|(?<quarter>kwartał(?:y|ów|ach|ami|om)|(?<one>kwartał(?:u|em)?|kwartale)|(?<adj>kwartaln\p{Ll}+)|(?<any>quarter)|quarters)"
        + @"|(?<year>lat(?:a|ach|ami|om)?|(?<one>rok(?:u|iem)?)|(?<adj>letni\p{Ll}*|roczn\p{Ll}+)|(?<any>year)|years|(?<=\d[ \u00A0\u202F]?)yrs?)"
        + @"|(?<hour>godzin(?:y|ach|ami|om)?|(?<one>godzin(?:a|ę|ie|ą))|godz(?=\.)|(?<adj>godzinn\p{Ll}+)|(?<any>hour)|hours|(?<=\d[ \u00A0\u202F]?)(?:(?-i:h)|hrs?))"
        + @"|(?<minute>minut(?:y|ach|ami|om)?|(?<one>minut(?:a|ę|cie|ą))|(?<adj>minutow\p{Ll}+)|(?<any>minute)|minutes|(?<=\d[ \u00A0\u202F]?)min))(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationUnit();

    // Units in other languages: no conversion, the same number is enough.
    [GeneratedRegex(@"\A(?:Tage?n?|Wochen?|Monate?n?|Jahre?n?|Stunden?|Minuten|jours?|semaines?|mois|ans?|années?|heures?|días?|semanas?|mes(?:es)?|años?|horas?|giorn[io]|settiman[ae]|mes[ei]|ann[io]"
        + @"|дн(?:ів|і|я|ей)|день|тижн\p{Ll}+|недел\p{Ll}+|місяц\p{Ll}+|месяц\p{Ll}*|рок(?:ів|и|у)|год\p{Ll}*|лет|час\p{Ll}*)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForeignUnitAtStart();

    [GeneratedRegex(@"\A(?:day|week|month|quarter|year|hour|minutes?\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishUnit();

    // A plural adjective after a space counts things: „3 miesięczne raty”, „5 tygodniowych urlopów”. „14 dniowe wypowiedzenie” is a period.
    [GeneratedRegex(@"\A(?!dniow\p{Ll}*e\z)\p{L}+(?:e|ych|ymi|ie)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CountedAdjective();

    [GeneratedRegex(@"(?<!\p{L})(?:(?<n>półtora|jedno|dwu|trzy|cztero|pięcio|sześcio|siedmio|ośmio|dziewięcio|dziesięcio|jedenasto|dwunasto|trzynasto|czternasto|piętnasto|szesnasto|osiemnasto"
        + @"|dwudziestocztero|dwudziesto|trzydziesto|czterdziestoośmio|czterdziesto|sześćdziesięcio|dziewięćdziesięcio)(?<u>dniow|dobow|tygodniow|miesięczn|letni|roczn|godzinn|minutow|kwartaln)\p{Ll}*"
        + @"|(?<half>półroc(?:zn\p{Ll}+|z[eau]|zem)|half\s+a\s+year))(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinedDuration();

    [GeneratedRegex(@"(?:(?<!\p{L})[IVX]{1,4}|\d\.?|(?i:pierwsz|drugi|ostatni|ubiegł|zeszł|bieżąc|first|second)\p{Ll}*)\s+\z", RegexOptions.CultureInvariant)]
    private static partial Regex CalendarPartBefore();

    [GeneratedRegex(@"\A\s+(?:19|20)\d\d(?!\d)")]
    private static partial Regex YearAfter();

    [GeneratedRegex(@"\A\s*\d")]
    private static partial Regex DigitAfter();

    [GeneratedRegex(@"\d[\s*_]*\z")]
    private static partial Regex NumberAtEnd();

    [GeneratedRegex(@"(?<!\p{L})(?:w\s+(?:ciągu|terminie|okresie|czasie)|przez|upływ\p{Ll}*|trwa\p{Ll}*|wynosi|within|for|after|period\s+of|lasts)\s+(?:(?:najpóźniej|do|jedn\p{Ll}+|pełn\p{Ll}+|cał\p{Ll}+|a|an|full)\s+){0,2}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleBefore();

    [GeneratedRegex(@"(?<!\p{L})na\s+(?:(?:pełn|cał)\p{Ll}+\s+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleLongerBefore();

    [GeneratedRegex(@"\A\s+(?:od|przed|from|before|after)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleAfter();

    [GeneratedRegex(@"\A\s+(?:\p{L}+\s+)?(?:okres|termin|wypowiedz|wyprzedz|gwarancj|rękojmi|czas|umow|przerw|opóźni|notice|period|term)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LastingThing();

    [GeneratedRegex(@"\A(?:robocz|kalendarzow|kolejn|pełn|ostatni|pierwsz|najbliższ|następ|dalsz|dodatkow|ustawow|po\z|sobie\z|working|business|calendar|full|consecutive|additional|further|more|next|last|following)\p{Ll}*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BetweenNumberAndUnit();

    [GeneratedRegex(@"\Atysi|\Athousand", RegexOptions.CultureInvariant)]
    private static partial Regex ThousandWord();

    [GeneratedRegex(@"\s+(?:i|and)\s+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AndBefore();

    [GeneratedRegex(@"[\s*_]*(?:(?<link>[-\u2010-\u2014/])|,?[\s*_]*(?<!\p{L})(?<link>do|lub|albo|bądź|i|oraz|to|or|and)|(?<link>,))[\s*_]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RangeLinkBefore();

    // "Option 2 – 14 days", "stage 3 and 14 days": the first number names a thing, it does not start a range.
    [GeneratedRegex(@"(?<!\p{L})(?:wariant|opcj|etap|krok|faz|część|części|pakiet|poziom|kategori|klas|typ|grup|zadani|wersj|umow|aneks|option|variant|step|stage|phase|level|tier|plan|category|class|type|group|version)\p{Ll}*\s*(?:nr\s*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedThing();

    // The number of a provision right before the unit. Without „stron”: „każda ze stron 14 dni przed końcem umowy”.
    [GeneratedRegex(@"(?:§+|(?<!\p{L})(?:art(?:yk\p{Ll}*)?|ust(?:ęp\p{Ll}*)?|par(?:agraf\p{Ll}*)?|p?pkt|punk\p{Ll}*|lit|nr|poz|rozdz\p{Ll}*|zał(?:ącznik\p{Ll}*)?|str|sec(?:tion)?|article|clause|no(?=\.)))\.?\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectReference();

    // "Articles 5 and 7", „ust. 3-7”, „§ 7”, „pkt 7”, "No. 7", "page 7".
    [GeneratedRegex(@"(?:§+|(?<!\p{L})(?:art(?:yk\p{Ll}*)?|ust(?:ęp\p{Ll}*)?|par(?:agraf\p{Ll}*)?|p?pkt|punk\p{Ll}*|lit|zd(?:ani\p{Ll}*)?|nr|numer\p{Ll}*|poz|pozycj\p{Ll}+|rozdz\p{Ll}*|zał|załącznik\p{Ll}*|str|stron\p{Ll}*"
        + @"|tab|tabel\p{Ll}+|rys|sec(?:tion)?|article|paragraph|clause|cl(?=\.)|item|page|pp?(?=\.)|no(?=\.)|note|part|chapter|annex|appendix|schedule|exhibit))\.?\s*(?:\d+\p{L}?\s*(?:,|i|oraz|lub|and|or|[-\u2013])\s*)*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceBefore();

    [GeneratedRegex(@"""(?<key>[^""\n]{1,80})""\s*:\s*""?\z")]
    private static partial Regex JsonKey();

    // A name that says the number is not a period.
    [GeneratedRegex(@"(?<!\p{L})(?:liczb|ilość|ilosc|szt|egzemplarz|osób|osob|kwot|cen[aęy]|koszt|opłat|kar[aęy](?!\p{L})|netto|brutto|vat|stawk|rabat|numer|wersj|price|amount|cost|fee|total|sum(?!\p{L})|count|qty|quantit|rate|id(?!\p{L})|version)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherQuantity();

    [GeneratedRegex(@"(?<!\p{L})(?:termin|okres|czas|gwarancj|rękojmi|wypowiedze|wyprzedze|trwa|ważnoś|opóźni|zwłok|karencj|przerw|urlop|staż|wiek|umowa\s+na|duration|period|terms?(?!\p{L})|time|warrant|guarantee|notice|deadline"
        + @"|delay|validity|retention|expir|age(?!\p{L})|Frist|Dauer|délai|durée|plazo|termine|строк|срок)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeWord();
}

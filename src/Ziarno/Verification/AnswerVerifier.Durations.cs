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
        /// Range of lengths in days that round to this period: "about 1500 hours" is 1450–1550 hours, at most 15% either way
        /// ("about 1 year" is not 6 months). Between days and months the tolerance is 10%: "about a month" against "30 days".
        /// </summary>
        public (decimal From, decimal To) RoundedDays(bool months)
        {
            var value = Alternative ?? Written ?? 1m;
            var days = value * DaysIn(Months, Size);
            if (months != Months || value == 0)
            {
                return (days * 0.9m, days * 1.1m);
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

            var half = Math.Min(step / 2 * DaysIn(Months, Size), days * 0.15m);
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

            // „3 miesięczne raty” are three instalments, not three months; „14 dniowy termin” and „3 miesięczne wypowiedzenie” are periods.
            if (unit.Groups["adj"].Success && spaced && CountedAdjective().IsMatch(unit.Value) && !SingularNoun().IsMatch(text.AsSpan(end)))
            {
                continue;
            }

            // „W 3 roku”, „do 5 dnia miesiąca”: an ordinal, not a length. „Art. 7 dni robocze…” and „art. 14b i 14h” are article numbers,
            // and "15% year over year" is a change.
            if ((unit.Groups["one"].Success && number.Value >= 2 && decimal.Truncate(number.Value) == number.Value)
                || number.Percent || number.Value > LongestDuration || DirectReference().IsMatch(Before(text, number.Start))
                || (unit.Index > 0 && char.IsDigit(text[unit.Index - 1]) && ReferenceBefore().IsMatch(Before(text, number.Start))))
            {
                continue;
            }

            Add(number);
            var english = EnglishUnit().IsMatch(unit.Value);
            for (var i = 0; i < 4 && RangeStart(text, number.Start) is { } link; i++)
            {
                if (NumberBefore(text, link.Position, byEnd, words: false) is not { } first
                    || first.Value > LongestDuration || first.Percent
                    || (link.Comma && i == 0 && (!source || first.Value >= number.Value))   // "amount 500, 14 days"; "7, 14 or 21 days" has "or" first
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
        if ((!unit.Groups["one"].Success && !unit.Groups["any"].Success) || DigitAfter().IsMatch(after) || CalendarAfter().IsMatch(after)
            || (unit.Groups["day"].Success && before.TrimEnd().EndsWith(" do", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // „Z upływem miesiąca” is its end, „z upływem miesiąca od doręczenia” a length. „W drugim roku od uruchomienia” is a place in time.
        var counted = SingleAfter().IsMatch(after);
        return SingleBefore().IsMatch(before) || (counted && WithPassingBefore().IsMatch(before))
            || (!unit.Groups["day"].Success && (SingleLongerBefore().IsMatch(before)
                || (counted && !CalendarPartBefore().IsMatch(before) && (unit.Groups["any"].Success ? ArticleBefore().IsMatch(before) : SingleObject().IsMatch(unit.Value)))));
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
        var bracket = false;
        for (var skipped = 0; ; skipped++)
        {
            // Also after a qualifier: "30 (thirty) calendar days".
            if (!bracket && position > 0 && text[position - 1] == ')')
            {
                bracket = true;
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

    /// <summary>The sign wanted in the source: no minus, a minus, or no minus but next to a word such as "reduced".</summary>
    private enum DurationSign
    {
        Plain,
        Minus,
        Shorter,
    }

    private sealed partial class SourceText
    {
        private List<Duration>? _durations;
        private HashSet<int>? _durationNumbers;
        private Dictionary<(bool Months, decimal Amount), List<int>>? _byAmount;
        private (decimal Days, int Index)[]? _byLength;
        private ILookup<decimal, NumberToken>? _byValue;
        private NumberToken[]? _sorted;
        private List<int>? _lines;
        private readonly Dictionary<int, TableRow> _rows = [];
        private readonly Dictionary<(Duration Duration, bool Rounded, DurationSign Sign), Span?> _foundDurations = [];

        /// <summary>
        /// The matching period of the source or, without one, a number without a unit that can be it: a table cell, a JSON field,
        /// "Term (days): 7". <paramref name="rounded"/>: the answer gives the period approximately; <paramref name="negative"/>: with
        /// a minus; <paramref name="positive"/>: whether it gives it as positive, so "-14 days" in the source does not match.
        /// </summary>
        public Span? Find(Duration duration, bool rounded, bool negative, Func<bool> positive, Func<Span, bool>? allowed)
        {
            return negative
                ? Remembered(DurationSign.Minus) ?? Remembered(DurationSign.Shorter)
                : Remembered(DurationSign.Plain) ?? (Remembered(DurationSign.Minus) is { } minus && !positive() ? minus : null);

            // The same period in thousands of answer lines is searched for once.
            Span? Remembered(DurationSign sign)
            {
                if (allowed is not null)
                {
                    return Search(duration, rounded, sign, allowed);
                }

                var key = (duration with { Span = default, Number = 0 }, rounded, sign);
                if (!_foundDurations.TryGetValue(key, out var found))
                {
                    _foundDurations[key] = found = Search(duration, rounded, sign, null);
                }

                return found;
            }
        }

        private Span? Search(Duration duration, bool rounded, DurationSign sign, Func<Span, bool>? allowed)
        {
            _durations ??= DurationsIn(_values, Tokens, source: true);
            foreach (var own in (rounded ? RoundedDurations() : SameDurations()).Select(i => _durations[i]))
            {
                if ((allowed is null || allowed(own.Span)) && SignFits(own.Number >= 0 ? own.Span with { Start = own.Number } : own.Span))
                {
                    return own.Span;
                }
            }

            _durationNumbers ??= [.. _durations.Select(d => d.Number)];
            foreach (var token in rounded ? RoundedNumbers() : SameNumbers())
            {
                if (!_durationNumbers.Contains(token.Start) && (allowed is null || allowed(token.Span))
                    && (sign != DurationSign.Minus || IsNegative(token.Span))   // the cheapest condition first
                    && MayBeDuration(token, out var needsUnit) && LabelMatches(token, needsUnit) && SignFits(token.Span))
                {
                    return token.Span;
                }
            }

            return null;

            bool SignFits(Span span) => IsNegative(span)
                ? sign == DurationSign.Minus
                : sign == DurationSign.Plain || (sign == DurationSign.Shorter && (MayBeNegative(span) || ShorterWord().IsMatch(Around(span))));

            ReadOnlySpan<char> Around(Span span)
            {
                var from = Math.Max(0, span.Start - 80);
                return _values.AsSpan(from, Math.Min(_values.Length, span.Start + span.Length + 40) - from);
            }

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

                var amounts = Amounts();
                return amounts.Length == 1
                    ? _byAmount.GetValueOrDefault((duration.Months, amounts[0])) ?? []
                    : amounts.SelectMany(a => _byAmount.GetValueOrDefault((duration.Months, a)) ?? []).Order();
            }

            IEnumerable<int> RoundedDurations()
            {
                _byLength ??= [.. _durations!.Select((d, i) => (d.InDays, i)).Order()];
                return Ranges().SelectMany(r => Between(_byLength, b => b.Days, r.From, r.To).Where(b => _durations![b.Index].Months == r.Months)).Select(b => b.Index).Order();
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
            // An amount, a rate and a number are not a period: "Penalty per day: 100", "price_per_month".
            bool LabelMatches(NumberToken token, bool needsUnit)
            {
                var same = Matches(new(duration.Months, duration.Size, token.Value, token.Span));
                if (ForeignUnitAtStart().IsMatch(AfterNumber(token)))
                {
                    return same;
                }

                var (parts, field) = Label(token.Start);
                var (time, counted, said) = (false, false, false);
                foreach (var (text, isUnit) in parts)
                {
                    var label = FieldWords(text).Replace('_', ' ').Replace('-', ' ');
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        continue;
                    }

                    said = true;
                    var (units, notUnit) = UnitsIn(label, isUnit, inBracket: time && !isUnit);
                    if (units.Count == 0 && isUnit)
                    {
                        // "unit: pcs" rules a period out, unless the field name is about time and the unit belongs to another field.
                        if (time || ForeignUnitAtStart().IsMatch(label))
                        {
                            continue;
                        }

                        return false;
                    }

                    if (!time)
                    {
                        var first = units.Count > 0 ? units[0].Index : TimeWord().Match(label) is { Success: true } word ? word.Index : int.MaxValue;
                        foreach (Match other in OtherQuantity().Matches(label))
                        {
                            if (other.Groups["count"].Success)
                            {
                                counted = true;   // "Number of days: 14" is a period, "Number of employees: 14" is not
                            }
                            else if (other.Index < first)
                            {
                                return false;
                            }
                        }

                        if (MetadataName().IsMatch(label) || (units.Count == 0 && notUnit < first)
                            || OtherUnit().Matches(label).Any(m => !NumberAtEnd().IsMatch(label.AsSpan(0, m.Index))))
                        {
                            return false;
                        }

                        time = units.Count == 0 && first < int.MaxValue;
                    }

                    if (units.Count > 0)
                    {
                        return units.Exists(u => Matches(new(u.Months, u.Size, token.Value, token.Span)));
                    }
                }

                return same && !needsUnit && (time || !said || (field && !counted));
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
        /// Whether a number without a unit can be a period. A number of an article, point or page, a case number ("14/26") and a number
        /// with another unit or a noun ("14 pieces") are not. <paramref name="needsUnit"/>: the number is followed by "business" or
        /// "from delivery", so the label has to give the unit.
        /// </summary>
        private bool MayBeDuration(NumberToken number, out bool needsUnit)
        {
            needsUnit = false;
            var after = _values.AsSpan(number.Start + number.Span.Length);
            var before = Before(_values, number.Start);
            if (number.Percent || HasUnit(_values, number) || (before.TrimEnd() is not [.., '|' or ';' or ':'] && ReferenceBefore().IsMatch(before)))
            {
                return false;
            }

            // "7. The buyer…", "7) list of persons", also inside a line: "…of the contract. 2. If the consumer…".
            if (after is ['/', >= '0' and <= '9', ..] || (number.Start > 1 && _values[number.Start - 1] == '/' && char.IsDigit(_values[number.Start - 2])))
            {
                return false;
            }

            if (after is ['.' or ')', ..] && before.TrimEnd(" \t\u00A0>#*(") is [] or [.., '\n' or '\r' or '.' or ';'])
            {
                return false;
            }

            var next = AfterNumber(number);
            if (next.IsEmpty || !char.IsLetter(next[0]))
            {
                return next.IsEmpty || number.Value > 10 || next[0] != ')' || number.Start == 0 || _values[number.Start - 1] is not ('(' or ' ');
            }

            needsUnit = !ForeignUnitAtStart().IsMatch(next);
            return !needsUnit || AfterPeriod().IsMatch(next);
        }

        private ReadOnlySpan<char> AfterNumber(NumberToken number)
        {
            var start = number.Start + number.Span.Length;
            return _values.AsSpan(start, Math.Min(60, _values.Length - start)).TrimStart(" \u00A0\u202F*_-");
        }

        /// <summary>
        /// What describes the number, the most important part first: a JSON key (<c>Field</c>) and the field with a unit next to it, the
        /// column header, the "Unit" column and the row name of a table or CSV, the start of the sentence ("Payment term (days):") or, for
        /// a number alone in its line, the line above.
        /// </summary>
        private (List<(string Text, bool IsUnit)> Parts, bool Field) Label(int position)
        {
            var from = Math.Max(0, position - 200);
            if (JsonKey().Match(Text, from, position - from) is { Success: true } key)
            {
                // An array ("values: [7, 14]") has to name time; a single value only must not name something else.
                return ([(key.Groups["key"].Value, false), (UnitField(position), true)], !key.Groups["list"].Success);
            }

            var row = RowAt(position);
            if (row.Separator != '\0')
            {
                var column = ColumnOf(row, position);
                var own = _values[row.Cells[column]..position].Trim(' ', '\t', '*', '_', '"');
                var header = _rows[row.Header];
                if (row.Separator == '|' || (own.Length == 0 && header.Start != row.Start))
                {
                    var unit = -1;
                    if (header.Start != row.Start)
                    {
                        unit = Array.FindIndex(header.Cells, c => UnitHeader().IsMatch(CellFrom(header, c)));
                    }

                    var named = Enumerable.Range(0, column).Select(c => Cell(row, c)).Where(c => c.Any(char.IsLetter)).Take(2);
                    return ([(own.Length == 0 ? "" : LastSentence(own), false), (header.Start == row.Start ? "" : Cell(header, column), false),
                        (unit < 0 ? "" : Cell(row, unit), true), .. named.Select(n => (n, false))], false);
                }
            }

            from = Math.Max(row.Start, position - 120);
            if (_values.AsSpan(from, position - from).TrimEnd() is [.., '|' or ';' or '{' or '}'])
            {
                return ([("?", false)], false);
            }

            var before = _values[from..position];
            before = ListBefore().Replace(before, "");   // „Terminy (dni): 7, 14, 30”
            if (before.AsSpan().Trim(" \t*_").IsEmpty)
            {
                return ([(LineAbove(from), false)], false);
            }

            var sentence = LastSentence(before);
            return ([(string.IsNullOrWhiteSpace(sentence) ? "?" : sentence, false)], false);
        }

        /// <summary>The line above a number that stands alone in its line; in a column of numbers, above the whole column.</summary>
        private string LineAbove(int line)
        {
            var above = _values.AsSpan(Math.Max(0, line - 200), Math.Min(200, line)).TrimEnd();
            while (true)
            {
                var start = above.LastIndexOf('\n') + 1;
                var text = above[start..];
                if (start == 0 || text.IsEmpty || text.ContainsAnyExcept("0123456789., \t\r"))
                {
                    return text.ToString();
                }

                above = above[..start].TrimEnd();
            }
        }

        /// <summary>The end of the text since the last start of a sentence or a comma. The full stop of an abbreviation („Okres (mies.)”) does not split.</summary>
        private static string LastSentence(string text)
        {
            for (var i = text.Length - 1; i >= 0; i--)
            {
                var rest = text.AsSpan(i + 1);
                if (text[i] is ';' or '{' or '}' or '|'
                    || (text[i] == ',' && !(i > 0 && char.IsDigit(text[i - 1]) && rest is [>= '0' and <= '9', ..]))
                    || (text[i] is '.' or '!' or '?' && (rest.IsWhiteSpace() || (char.IsWhiteSpace(rest[0]) && char.IsUpper(rest.TrimStart()[0])))))
                {
                    return rest.ToString();
                }
            }

            return text;
        }

        /// <summary>The unit from another field of the same object: <c>{"wartosc": 14, "jednostka": "dni"}</c>.</summary>
        private string UnitField(int position)
        {
            var from = Math.Max(0, position - 300);
            var start = Text.AsSpan(from, position - from).LastIndexOfAny('{', '}') + 1 + from;
            var to = Math.Min(Text.Length, position + 300);
            var end = Text.AsSpan(position, to - position).IndexOfAny('{', '}');
            return SiblingUnit().Match(Text, start, (end < 0 ? to : position + end) - start) is { Success: true } unit ? unit.Groups["unit"].Value : "";
        }

        /// <summary>A line of text; in a Markdown table and CSV with the starts of the columns and the number of the header line.</summary>
        /// <param name="Start">Start of the line.</param>
        /// <param name="End">End of the line without the line break.</param>
        /// <param name="Separator">The character between columns; <c>\0</c> when it is not a table.</param>
        /// <param name="Cells">Starts of the columns.</param>
        /// <param name="Header">Number of the first line of this table.</param>
        private sealed record TableRow(int Start, int End, char Separator, int[] Cells, int Header);

        private TableRow RowAt(int position)
        {
            _lines ??= [0, .. LineEnds().Matches(_values).Select(m => m.Index + 1)];
            var index = _lines.BinarySearch(position);
            index = index < 0 ? ~index - 1 : index;
            if (_rows.TryGetValue(index, out var known))
            {
                return known;
            }

            // Up the table to its header or to a line that already knows it.
            var rows = new List<TableRow>();
            var header = index;
            for (var i = index; i >= 0; i--)
            {
                var above = _rows.GetValueOrDefault(i) ?? ReadRow(i);
                if (rows.Count > 0 && (above.Separator != rows[0].Separator || (above.Separator != '|' && above.Cells.Length != rows[0].Cells.Length)))
                {
                    break;
                }

                if (above.Header >= 0)
                {
                    header = above.Header;
                    break;
                }

                rows.Add(above);
                header = i;
                if (above.Separator == '\0')
                {
                    break;
                }
            }

            for (var i = 0; i < rows.Count; i++)
            {
                _rows[index - i] = rows[i] with { Header = header };
            }

            return _rows[index];
        }

        private TableRow ReadRow(int index)
        {
            var start = _lines![index];
            var end = index + 1 < _lines.Count ? _lines[index + 1] - 1 : _values.Length;
            var text = _values.AsSpan(start, end - start);
            var separator = text.TrimStart() is ['{' or '[', ..] ? '\0' : text.Contains('|') ? '|' : text.Contains('\t') ? '\t' : text.Contains(';') ? ';' : '\0';
            var cells = new List<int> { start };
            if (separator != '\0')
            {
                var fields = separator == '|' ? text : HideQuotedFields(text);
                for (var i = 0; i < fields.Length; i++)
                {
                    if (fields[i] == separator)
                    {
                        cells.Add(start + i + 1);
                    }
                }
            }

            return new(start, end, separator, [.. cells], -1);
        }

        private static int ColumnOf(TableRow row, int position)
        {
            var index = Array.BinarySearch(row.Cells, position);
            return index < 0 ? ~index - 1 : index;
        }

        private string Cell(TableRow row, int column) => column < row.Cells.Length ? CellFrom(row, row.Cells[column]) : "";

        private string CellFrom(TableRow row, int start)
        {
            var end = _values.AsSpan(start, row.End - start).IndexOf(row.Separator);
            return _values.Substring(start, Math.Min(end < 0 ? row.End - start : end, 200)).Trim(' ', '\t', '"', '\r');
        }
    }

    /// <summary>
    /// Units of time in which the label gives the number: "Term (days)", „okres_mies”, "duration_months". <c>NotUnit</c>: the place of the
    /// first name of time that is not such a unit: "per month", "year", "Delivery day".
    /// </summary>
    private static (List<(int Index, bool Months, decimal Size)> Units, int NotUnit) UnitsIn(string label, bool unitOnly, bool inBracket)
    {
        var (units, notUnit) = (new List<(int, bool, decimal)>(), int.MaxValue);
        foreach (Match unit in LabelUnit().Matches(label))
        {
            var before = label.AsSpan(0, unit.Index);
            if (NumberAtEnd().IsMatch(before) || UnitOf(unit) is not { } scale)
            {
                continue;   // "within 14 days: 5"
            }

            var bracket = before.TrimEnd() is [.., '(' or '['];
            if (!unitOnly && !bracket && (unit.Groups["one"].Success || PerUnitBefore().IsMatch(before)))
            {
                notUnit = Math.Min(notUnit, unit.Index);
            }
            else if (!inBracket || bracket || InUnitsBefore().IsMatch(before))
            {
                units.Add((unit.Index, scale.Months, scale.Size));
            }
        }

        return (units, notUnit);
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
        + @"|(?<week>tygodni(?:e|ach|ami|om)?|(?<one>tydzień|tygodni(?:a|u|em))|(?<=[\d*_)][ \u00A0\u202F]?)tyg|(?<adj>tygodniow\p{Ll}+)|(?<any>week)|weeks)"
        + @"|(?<month>miesi(?:ące|ęcy|ącach|ącami|ącom)|(?<one>miesiąc(?:a|u|em)?)|(?<=[\d*_)][ \u00A0\u202F]?)(?:mies|m-c[eya]?)|(?<adj>miesięczn\p{Ll}+)|(?<any>month)|months)"
        + @"|(?<quarter>kwartał(?:y|ów|ach|ami|om)|(?<one>kwartał(?:u|em)?|kwartale)|(?<adj>kwartaln\p{Ll}+)|(?<any>quarter)|quarters)"
        + @"|(?<year>lat(?:a|ach|ami|om)?|(?<one>rok(?:u|iem)?)|(?<adj>letni\p{Ll}*|roczn\p{Ll}+)|(?<any>year)|years|(?<=[\d*_)][ \u00A0\u202F]?)yrs?)"
        + @"|(?<hour>godzin(?:ach|ami|om)?|(?<any>godziny)|(?<one>godzin(?:a|ę|ie|ą))|godz|(?<adj>godzinn\p{Ll}+)|(?<any>hour)|hours|(?<=[\d*_)][ \u00A0\u202F]?)(?:(?-i:h)|hrs?))"
        + @"|(?<minute>minut(?:ach|ami|om)?|(?<any>minuty)|(?<one>minut(?:a|ę|ą)|minucie)|(?<adj>minutow\p{Ll}+)|(?<any>minute)|minutes|(?<=[\d*_)][ \u00A0\u202F]?)min))(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationUnit();

    // A unit in the name of a field or column, also without Polish diacritics. "one": a singular name, which outside brackets means a number
    // ("year: 2") or a rate. "min" is minutes only in brackets and after a word about time, because it usually means "minimum".
    [GeneratedRegex(@"(?<!\p{L})(?:(?<day>dni(?:ach|ami|om)?|dób|dob|days|(?<=[(\[]\s?)d(?=\s?[)\]])|(?<one>dzień|dzien|dnia|dniu|dob(?:a|ę|ą|ie|y)|day))"
        + @"|(?<week>tygodni(?:e|ach|ami|om)?|tyg|weeks|(?<one>tydzień|tydzien|tygodni(?:a|u|em)|week))"
        + @"|(?<month>miesi(?:ące|ęcy|ącach|ącami|ącom|ace|ecy|acach)|mies|m\sc[eya]?|mc|months|(?<one>miesi[ąa]c(?:a|u|em)?|month))"
        + @"|(?<quarter>kwarta[łl](?:y|ów|ow|ach)|quarters|(?<one>kwarta[łl](?:u|em)?|kwartale|quarter))"
        + @"|(?<year>lat(?:a(?!\s*(?:19|20)\d\d)|ach|ami|om)?|years|yrs?|(?<one>rok(?:u|iem)?|year))"
        + @"|(?<hour>godzin(?:y|ach|ami|om)?|godz|(?-i:h)|hours|hrs?|(?<one>godzin(?:a|ę|e|ie|ą)|hour))"
        + @"|(?<minute>minut(?:y|ach|ami|om)?|minutes|(?<=(?:[(\[]|(?:czas\p{Ll}*|time|duration)\s)\s?)min|(?<one>minut(?:a|ę|e|ą)|minute)))(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabelUnit();

    [GeneratedRegex(@"(?:/|(?<!\p{L})(?:za|na|per|co|each|every|każd\p{Ll}+))\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PerUnitBefore();

    [GeneratedRegex(@"(?<!\p{L})(?:w|in)\s+(?:pełnych\s+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InUnitsBefore();

    // After the number in a "Term (days)" cell: "14 business", "14 from delivery", "7 or 14".
    [GeneratedRegex(@"\A(?:(?:robocz|kalendarzow|kolejn|pełn|licz)\p{Ll}*|od|przed|po|lub|albo|i|oraz|do|or|and|to|from|before|after|business|working|calendar)(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AfterPeriod();

    [GeneratedRegex(@"\A\s+\p{L}+(?:enie|anie)(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex SingularNoun();

    // "7, 14 and " before the last number of a list.
    [GeneratedRegex(@"(?:(?<![\p{L}\d.,])\d{1,7}(?:[.,]\d+)?[\s*_]*(?:[,;/\u2013-]|(?:i|oraz|lub|albo|do|and|or|to)(?!\p{L}))[\s*_]*)+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListBefore();

    [GeneratedRegex("\n")]
    private static partial Regex LineEnds();

    [GeneratedRegex(@"""[^""\n]{0,30}(?<!\p{L}\p{L}m)(?:units?|jednostk\p{L}{1,2}|uom)""\s*:\s*""(?<unit>[^""\n]{1,30})""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SiblingUnit();

    [GeneratedRegex(@"\A\W*(?:jedn\p{L}*|j\.?\s?m|units?|uom)\W*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitHeader();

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

    [GeneratedRegex(@"(?:(?<!\p{L})[IVX]{1,4}|\d\.?|(?<!\p{L})(?i:(?:pierwsz|drugi|trzeci|czwart|każd|dan|ostatni|ubiegł|zeszł|bieżąc|obecn|minion|poprzedn|zamknięt|zakończon)\p{Ll}*|tym|tamtym|first|second|this|last"
        + @"|(?<!(?:przez|na|for)\s+(?:the\s+)?)(?:(?:kolejn|następn|przyszł)\p{Ll}*|next)))\s+\z", RegexOptions.CultureInvariant)]
    private static partial Regex CalendarPartBefore();

    [GeneratedRegex(@"\A\s+(?:19|20)\d\d(?!\d)")]
    private static partial Regex YearAfter();

    // „W ciągu roku kalendarzowego”, „z upływem miesiąca kalendarzowego”: a calendar period.
    [GeneratedRegex(@"\A\s+(?:kalendarzow|obrotow|szkoln|podatkow|akademick|bieżąc|poprzedn|następn|end(?!\p{L}))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CalendarAfter();

    [GeneratedRegex(@"\A\s*\d")]
    private static partial Regex DigitAfter();

    [GeneratedRegex(@"\d[\s*_]*\z")]
    private static partial Regex NumberAtEnd();

    [GeneratedRegex(@"(?<!\p{L})(?:w\s+(?:ciągu|terminie|okresie|czasie)|przez|upływ(?:ie|u)|trwa\p{Ll}*|wynosi|within|for|after|period\s+of|lasts)\s+(?:(?:najpóźniej|do|jedn\p{Ll}+|pełn\p{Ll}+|cał\p{Ll}+|a|an|full)\s+){0,2}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleBefore();

    [GeneratedRegex(@"(?<!\p{L})upływem\s+(?:(?:jedn|pełn|cał)\p{Ll}+\s+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WithPassingBefore();

    [GeneratedRegex(@"(?<!\p{L})(?:an?|one)\s+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArticleBefore();

    // „Miesiąc przed terminem”, „rok od podpisania”; not „w roku od…”.
    [GeneratedRegex(@"\A(?:rok|miesiąc|tydzień|kwartał|godzinę|minutę)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleObject();

    // „Umowa na rok”; not „raz na tydzień” or „40 godzin na tydzień”.
    [GeneratedRegex(@"(?<!(?:raz|razy|godzin\p{L}*|dni|minut\p{L}*|zł|%|spotka\p{L}*|częś\p{L}+)\s+)(?<!\p{L})na\s+(?:(?:pełn|cał)\p{Ll}+\s+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleLongerBefore();

    [GeneratedRegex(@"\A\s+(?:od|przed|from|before|after)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleAfter();

    [GeneratedRegex(@"\A\s+(?:(?!(?:w|we|z|ze|za|do|na|od|po|przed|o|i|lub|oraz|in|of|for|within|and|or)\s)\p{L}+\s+)?(?:okres|termin|wypowiedz|wyprzedz|gwarancj|rękojmi|czas|umow|przerw|opóźni|notice|period|term)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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

    [GeneratedRegex(@"""(?<key>[^""\n]{1,80})""\s*:\s*(?<list>\[[^\[\]{}:]{0,160})?""?\z")]
    private static partial Regex JsonKey();

    // A name that says the number is not a period. "count" counts things, and with a unit of time a period ("Number of days").
    [GeneratedRegex(@"(?<!\p{L})(?:(?<count>liczb|ilość|ilosc|total|count|qty|quantit)|egzemplarz|osób|osob|kwot|cen[aęy]|koszt|opłat|oplat|kar[aęy](?!\p{L})|netto|brutto|vat|stawk|rabat"
        + @"|numer|wersj|price|amount|cost|fee|sum(?!\p{L})|rate|id(?!\p{L})|version)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherQuantity();

    // Housekeeping fields, only as the whole name: "limit" yes, "time limit" no.
    [GeneratedRegex(@"\A\W*(?:page|strona|limit|offset|lp|nr|no|index|indeks|idx|poz|pozycja|status|code|kod|level|poziom|priority|priorytet|score|step|krok|size|rozmiar|port|order|kolejność|kolejnosc|top|skip|take)"
        + @"(?:\W+(?:nr|no|size|number|index|id|code))?\W*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetadataName();

    [GeneratedRegex(@"(?<!\p{L})(?:zł|pln|eur|usd|gbp|chf|gr|szt|egz|kg|km)(?!\p{L})|[€$£%²³]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherUnit();

    [GeneratedRegex(@"(?<!\p{L})(?:termin|okres|czas|gwarancj|rękojmi|wypowiedze|wyprzedze|trwa|ważnoś|opóźni|zwłok|karencj|przerw|urlop|staż|wiek|umowa\s+na|duration|period|terms?(?!\p{L})|time|warrant|guarantee|notice|deadline"
        + @"|delay|validity|retention|expir|age(?!\p{L})|Frist|Dauer|délai|durée|plazo|termine|строк|срок)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeWord();
}

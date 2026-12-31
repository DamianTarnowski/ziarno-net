using System.Globalization;
using System.Text.RegularExpressions;

namespace Ziarno.Verification;

// Calculations made by the model: "10,650.00 in total" is not in the source, but it follows from "9,400.00" and "1,250.00", which are. The claim
// stays unsupported and gets its calculation. The operands have to be in the answer or in one row of the source, because almost any number can be
// put together from arbitrary numbers of a long document.
public static partial class AnswerVerifier
{
    private const int NearbyNumbers = 20;      // that many numbers of the answer before the result and that many after it
    private const int LongestSum = 20;
    private const int LongestRow = 12;         // numbers in a row of the source
    private const int LargestSource = 20_000;  // numbers in a source whose rows are searched
    private const int MostCalculations = 200;
    private const int MostRows = 100_000;      // rows of the sources searched for one answer
    private const decimal LargestOperand = 1_000_000_000_000_000m;

    /// <summary>A number of the answer after the check.</summary>
    /// <param name="Token">The number.</param>
    /// <param name="Negative">The answer gives it with a minus sign.</param>
    /// <param name="Currency">The currency next to the number.</param>
    /// <param name="Claim">The index of the claim.</param>
    /// <param name="Found">The place in a source that supports it; null when there is none.</param>
    /// <param name="OtherCurrency">The source gives this amount in another currency.</param>
    /// <param name="Scope">The sources it was looked for in.</param>
    private readonly record struct CheckedNumber(
        NumberToken Token, bool Negative, Currencies Currency, int Claim, (int Source, int Start)? Found, bool OtherCurrency, IReadOnlyList<int> Scope);

    /// <param name="Token">A number of the answer or of the source.</param>
    /// <param name="Value">The value without its sign, already scaled for a table in thousands.</param>
    /// <param name="Alternative">The second reading of the notation.</param>
    /// <param name="Negative">The number has a minus sign.</param>
    /// <param name="Currency">The currency of a number of the answer.</param>
    /// <param name="Source">The source of the number; null for a number of the answer.</param>
    /// <param name="Scale">By how much the value from a table was scaled.</param>
    private readonly record struct Operand(
        NumberToken Token, decimal Value, decimal? Alternative, bool Negative, Currencies Currency = Currencies.None, SourceText? Source = null, decimal Scale = 1m)
    {
        public decimal Signed => Negative ? -Value : Value;

        public string Text => Token.Text;

        /// <summary>None when unknown.</summary>
        public Currencies KnownCurrency => Token.Percent ? Currencies.None : Source is null ? Currency : Source.OwnCurrencies(Token);
    }

    /// <param name="Value">The number of the answer without its sign.</param>
    /// <param name="Negative">The answer gives it with a minus sign.</param>
    /// <param name="MayBeNegative">No minus sign, but the answer speaks of a loss, a difference or a change next to it.</param>
    /// <param name="IsDifference">The answer speaks of a difference or a change next to it.</param>
    /// <param name="Currency">The currency of the number; "not money" for percentage points.</param>
    /// <param name="Rounding">Decimal places of a percentage; null when it is not one.</param>
    /// <param name="Significant">Significant digits of an approximate number; null for an exact one.</param>
    /// <param name="Multiplier">The multiplier written next to the number ("thousand").</param>
    private readonly record struct Result(
        decimal Value, bool Negative, bool MayBeNegative, bool IsDifference, Currencies Currency, int? Rounding, int? Significant, decimal Multiplier)
    {
        /// <summary>Whether this is the result of the addition, including the sign. A sum of deductions alone may be given without a minus sign ("deducted in total…").</summary>
        public bool Accepts(decimal total, bool onlyNegative) =>
            Equals(Math.Abs(total)) && (Negative ? total < 0 : total > 0 || onlyNegative || MayBeNegative);

        public bool Equals(decimal calculated) =>
            Rounding is { } decimals ? Math.Round(calculated, Math.Min(decimals, 28), MidpointRounding.AwayFromZero) == Value
            : Significant is { } digits ? calculated != 0 && Round(calculated, digits) == Value
            : calculated == Value;

        /// <summary>Whether all known currencies of the result and the operands can be the same one.</summary>
        public bool SameCurrency(IEnumerable<Operand> operands)
        {
            var common = Currency == Currencies.None ? Currencies.Any | Currencies.NotMoney : Currency;
            foreach (var operand in operands)
            {
                common &= operand.KnownCurrency is var known and not Currencies.None ? known : common;
            }

            return common != Currencies.None;
        }
    }

    private static void AddCalculations(string answer, string masked, List<Claim> claims, List<CheckedNumber> numbers, IReadOnlyList<SourceText> sources)
    {
        var (left, rows, from) = (MostCalculations, MostRows, 0);
        var operands = new List<Operand>();
        if (numbers.Exists(n => n.Found is null))
        {
            foreach (var number in numbers)
            {
                if (number.Found is { } found && MayBeOperand(masked, number.Token))
                {
                    // "EUR 1,476 (1,200 and 276)": the source knows the currency of the operands.
                    var currency = number.Currency != Currencies.None ? number.Currency : sources[found.Source].CurrenciesAt(found.Start);
                    operands.Add(new(number.Token, number.Token.Value, number.Token.Alternative, number.Negative, currency));
                }
            }
        }

        foreach (var number in numbers)
        {
            while (from < operands.Count && operands[from].Token.Start < number.Token.Start)
            {
                from++;
            }

            // A number that the source gives with another sign or in another currency is wrong even if it can be calculated.
            if (number.Found is not null || number.OtherCurrency || !MayBeOperand(masked, number.Token) || number.Scope.Any(i => sources[i].Mentions(number.Token)))
            {
                continue;
            }

            if (left-- == 0)
            {
                return;
            }

            // Many operands give a short number by accident, so they are looked for closer to it.
            var nearby = MeaningfulDigits(number.Token) switch { <= 2 => 4, 3 => 10, _ => NearbyNumbers };
            if (CalculationOf(answer, masked, number, operands[Math.Max(0, from - nearby)..Math.Min(operands.Count, from + nearby)], sources, ref rows) is { } calculation)
            {
                claims[number.Claim] = claims[number.Claim] with { Calculation = calculation };
            }
        }
    }

    /// <summary>A year and a date without a year ("28.12") are not operands.</summary>
    private static bool MayBeOperand(string text, NumberToken number) =>
        number.Value is > 0 and < LargestOperand && number.Alternative is null or (> 0 and < LargestOperand) && !IsYearLike(text, number) && ShortDateOf(text, number) is null;

    private static string? CalculationOf(string answer, string masked, CheckedNumber number, List<Operand> nearby, IReadOnlyList<SourceText> sources, ref int rows)
    {
        var token = number.Token;
        var points = !token.Percent && PercentagePoints().IsMatch(masked.AsSpan(token.Start + token.Text.Length));
        var (before, end) = (Math.Max(0, token.Start - 60), token.Start + token.Text.Length);
        var isDifference = DifferenceWord().IsMatch(masked.AsSpan(before, Math.Min(masked.Length, end + 40) - before));
        var approximate = !token.Percent && (token.Multiplier != 1m || ApproximationBefore(answer, token.Start));
        var result = new Result(token.Value, number.Negative, isDifference || SaysNegative(OwnWords(masked, token.Start)), isDifference,
            points ? Currencies.NotMoney : number.Currency, token.Percent ? token.DecimalPlaces : null, approximate ? token.Significant : null, token.Multiplier);

        // A short number ("24", "3%") comes out of accidental operands too easily, so its operands have to be in the same line of the answer.
        var digits = MeaningfulDigits(token);
        var isShort = digits < (token.Percent ? 2 : 3);
        if (isShort)
        {
            var start = token.Start == 0 ? 0 : masked.LastIndexOf('\n', token.Start - 1) + 1;
            var newLine = masked.IndexOf('\n', token.Start);
            nearby = nearby.FindAll(o => o.Token.Start >= start && (newLine < 0 || o.Token.Start < newLine));
        }

        if (Calculate(nearby, sums: true) is { } calculation)
        {
            return calculation;
        }

        // An answer that repeats its operands: "9,400 of salary (… 9,400 …)".
        var distinct = nearby.DistinctBy(o => (o.Value, o.Negative, o.Token.Percent)).ToList();
        if (distinct.Count < nearby.Count && Calculate(distinct, sums: true) is { } withoutRepeated)
        {
            return withoutRepeated;
        }

        // When the rows have more pairs of numbers than there are results with that many digits, almost every wrong number would get a calculation.
        if (isShort || number.Scope.Sum(i => (double)sources[i].PairsInRows) * (token.Percent ? 2 : 1) > Math.Pow(10, digits))
        {
            return null;
        }

        foreach (var source in number.Scope)
        {
            foreach (var row in sources[source].NumberRows)
            {
                if (rows-- <= 0)
                {
                    return null;
                }

                if (Calculate(row, sums: false) is { } inRow)
                {
                    return inRow;
                }
            }
        }

        return null;

        string? Calculate(IReadOnlyList<Operand> operands, bool sums)
        {
            // "$9,400 + $1,250": the thousands comma is the second reading, so all operands are read first one way and then the other.
            for (var pass = 0; pass < 2; pass++)
            {
                var (wanted, read) = (result, operands);
                if (pass == 1)
                {
                    if (IsPolish(token) || (token.Alternative is null && !operands.Any(o => o.Alternative is not null)))
                    {
                        break;
                    }

                    wanted = token.Alternative is not { } other ? result : result with
                    {
                        Value = other,
                        Rounding = token.Percent ? token.AlternativeDecimalPlaces : null,
                        Significant = approximate ? Significant(other.ToString(CultureInfo.InvariantCulture)) : null,
                    };
                    read = [.. operands.Where(o => !IsPolish(o.Token)).Select(o => o with { Value = o.Alternative ?? o.Value })];
                }

                var calculated = token.Percent ? Share(wanted, [.. read.Where(o => !o.Token.Percent)]) : null;
                calculated ??= token.Percent || points ? SumOrDifference(wanted with { Rounding = null }, [.. read.Where(o => o.Token.Percent)], sums) : null;
                calculated ??= token.Percent ? null : SumOrDifference(wanted, [.. read.Where(o => !o.Token.Percent)], sums);
                if (calculated is not null)
                {
                    return calculated;
                }
            }

            return null;
        }
    }

    /// <summary>"3 750" and "2,50": a space between thousands or a decimal comma, so this is not English notation.</summary>
    private static bool IsPolish(NumberToken token) => token.Alternative is null && PolishNotation().IsMatch(token.Text);

    /// <summary>The words right before the number, from the previous number or the beginning of the sentence.</summary>
    private static ReadOnlySpan<char> OwnWords(string text, int position)
    {
        var words = Before(text, position);
        words = words[Math.Max(0, words.Length - 80)..];
        return words[(words.LastIndexOfAny("\n.;:0123456789") + 1)..];
    }

    private static string? SumOrDifference(Result result, List<Operand> operands, bool sums)
    {
        for (var i = 0; i < operands.Count; i++)
        {
            for (var j = i + 1; j < operands.Count; j++)
            {
                var (a, b) = (operands[i], operands[j]);
                if (result.Accepts(a.Signed + b.Signed, onlyNegative: a.Negative && b.Negative) && result.SameCurrency([a, b]))
                {
                    return Terms(result, a, b);
                }

                // "North +6.1%, east −11.8%, a difference of 17.9"; without such a word it is rather a sum that lost a minus sign.
                if (result.Equals(Math.Abs(a.Signed - b.Signed)) && (a.Negative == b.Negative || result.IsDifference) && result.SameCurrency([a, b]))
                {
                    var (first, second) = a.Signed > b.Signed != result.Negative ? (a, b) : (b, a);
                    return Terms(result, first, second with { Negative = !second.Negative });
                }
            }
        }

        // The sum of consecutive numbers: items of a list or cells of a row.
        for (var i = 0; sums && i < operands.Count; i++)
        {
            var (total, onlyNegative) = (0m, true);
            for (var j = i; j < operands.Count && j - i < LongestSum; j++)
            {
                total += operands[j].Signed;
                onlyNegative &= operands[j].Negative;
                if (j - i >= 2 && result.Accepts(total, onlyNegative) && operands.GetRange(i, j - i + 1) is var terms && result.SameCurrency(terms))
                {
                    return Terms(result, [.. terms]);
                }
            }
        }

        return null;
    }

    /// <summary>"9,400.00 + 1,250.00"; when the answer gives a negative result without a minus sign, the operands have their signs reversed.</summary>
    private static string Terms(Result result, params Operand[] terms)
    {
        var flip = !result.Negative && terms.Sum(t => t.Signed) < 0;
        if (terms.Length == 2 && terms[0].Negative != flip && terms[1].Negative == flip)
        {
            Array.Reverse(terms);
        }

        var text = string.Concat(terms.Select((term, i) => (i, term.Negative != flip) switch
        {
            (0, false) => term.Text,
            (0, true) => "−" + term.Text,
            (_, false) => " + " + term.Text,
            (_, true) => " − " + term.Text,
        }));

        // A table in thousands and an answer with the full amount.
        return terms[0].Scale is var scale && scale != 1m && scale != result.Multiplier && terms.All(t => t.Scale == scale) ? $"({text}) × {scale:0}" : text;
    }

    /// <summary>A percentage as a change ("from 1,910,780 to 1,842,300, so 3.6% less") or a share of the whole.</summary>
    private static string? Share(Result result, List<Operand> operands)
    {
        foreach (var whole in operands)
        {
            foreach (var part in operands)
            {
                if (part.Token.Start == whole.Token.Start || part.Value > whole.Value * 1_000 || whole.Value > part.Value * 100_000)
                {
                    continue;
                }

                if (part.Negative == whole.Negative && !(result.Negative && part.Value > whole.Value)
                    && result.Equals(Math.Abs(part.Value - whole.Value) / whole.Value * 100) && result.SameCurrency([part, whole]))
                {
                    var (first, second) = part.Value > whole.Value || result.Negative ? (part, whole) : (whole, part);
                    return $"({first.Text} − {second.Text}) / {whole.Text}";
                }

                if ((part.Negative == whole.Negative ? !result.Negative : result.Negative || result.MayBeNegative)
                    && result.Equals(part.Value / whole.Value * 100) && result.SameCurrency([part, whole]))
                {
                    return $"{(result.Negative ? "−" : "")}{part.Text} / {whole.Text}";
                }
            }
        }

        return null;
    }

    /// <summary>Digits that say something: "26,000" has 4, not 5, because round amounts are easier to put together; "300" and "300.00" have 1; "10,650.37" has 7.</summary>
    private static int MeaningfulDigits(NumberToken number)
    {
        if (number.DecimalPlaces > 0 && number.Value % number.Multiplier != 0)
        {
            return number.Significant;
        }

        var digits = string.Concat(number.Text.Where(char.IsDigit)).TrimStart('0');
        digits = number.Alternative is null ? digits[..Math.Max(0, digits.Length - number.DecimalPlaces)] : digits;   // "45,000" is also 45 thousand
        return Math.Max(digits.TrimEnd('0').Length, digits.Length >= 5 ? 4 : 1);
    }

    private sealed partial class SourceText
    {
        private List<Operand[]>? _numberRows;
        private long? _pairsInRows;

        /// <summary>Whether this value is anywhere in the source.</summary>
        public bool Mentions(decimal value) => FirstFrom(TokensByValue(), value) is var i && i < TokensByValue().Length && TokensByValue()[i].Value == value;

        /// <summary>Whether the source gives this number, with any sign and currency, also in a table in thousands and after rounding.</summary>
        public bool Mentions(NumberToken number)
        {
            if (Mentions(number.Value) || (number.Alternative is { } other && Mentions(other)))
            {
                return true;
            }

            if (number.Approximate)
            {
                var values = TokensByValue();
                var (low, high) = RoundedFrom(number.Value, number.Significant);
                for (var i = FirstFrom(values, low); i < values.Length && values[i].Value <= high; i++)
                {
                    if (values[i].Value != 0 && Round(values[i].Value, number.Significant) == number.Value)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>How many pairs of operands all rows have.</summary>
        public long PairsInRows => _pairsInRows ??= NumberRows.Sum(r => (long)r.Length * (r.Length - 1));

        /// <summary>The numbers of one line of text or row of a table, and in JSON of one object. A row of a table in thousands is there a second time with scaled values.</summary>
        public IReadOnlyList<Operand[]> NumberRows
        {
            get
            {
                if (_numberRows is not null)
                {
                    return _numberRows;
                }

                _numberRows = [];
                var row = new List<Operand>();
                for (var i = 0; Tokens.Count <= LargestSource && i < Tokens.Count; i++)
                {
                    var token = Tokens[i];
                    if (row.Count > 0 && _values.AsSpan(row[^1].Token.Start, token.Start - row[^1].Token.Start).IndexOfAny('\n', '{', '}') >= 0)
                    {
                        Close();
                    }

                    if (MayBeOperand(_values, token))
                    {
                        row.Add(new(token, token.Value, token.Alternative, IsNegative(token.Span), Source: this));
                    }
                }

                Close();
                return _numberRows;

                void Close()
                {
                    if (row.Count is >= 2 and <= LongestRow)
                    {
                        _numberRows.Add([.. row]);
                        if (row.Exists(o => ScalesOf(o.Token).Count > 0))
                        {
                            _numberRows.Add([.. row.Select(o => ScalesOf(o.Token) is [var scale, ..] && Scaled(o.Value, scale) is { } scaled
                                ? o with { Value = scaled, Scale = scale, Alternative = o.Alternative is { } other ? Scaled(other, scale) : null } : o)]);
                        }
                    }

                    row.Clear();
                }
            }
        }
    }

    [GeneratedRegex(@"\d\s\d|,\d+(?![\d.,])", RegexOptions.CultureInvariant)]
    private static partial Regex PolishNotation();

    [GeneratedRegex(@"\A[\s*_]*(?:pkt\.?\s*proc|punkt\p{L}*\s+procent|p\.\s?p\.|pp(?!\p{L})|percentage\s+points?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentagePoints();

    [GeneratedRegex(@"(?<!\p{L})(?:różni|odstęp|rozpięto|między|więcej|mniej(?!\p{L})|wyższ|niższ|większ|mniejsz|zmian|zmieni|wzr[oó]s|spad|popraw|pogorsz"
        + @"|differ|gap|between|more(?!\p{L})|less(?!\p{L})|higher|lower|chang|increas|decreas|rose|fell|grew|improv|swing)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DifferenceWord();
}

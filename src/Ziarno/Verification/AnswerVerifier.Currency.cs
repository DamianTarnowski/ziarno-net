using System.Text.RegularExpressions;

namespace Ziarno.Verification;

// The currency of an amount: "1,230 EUR" is not supported by "1,230 USD". When the source shows the currency of that amount (next to it, in the
// column header, in a JSON field), the answer has to give the same one. When it does not, any currency the source mentions will do, and when the
// source says nothing about currencies, the number alone is enough.
public static partial class AnswerVerifier
{
    [Flags]
    private enum Currencies
    {
        None = 0,
        Pln = 1,
        Eur = 2,
        Usd = 4,
        Gbp = 8,
        Chf = 16,
        Czk = 32,
        Huf = 64,
        Nok = 128,
        Sek = 256,
        Dkk = 512,
        Cad = 1024,
        Aud = 2048,
        Jpy = 4096,
        Uah = 8192,
        Other = 16384,                      // all remaining ones together
        NotMoney = 32768,                   // "100 pcs"
        Dollar = Usd | Cad | Aud,           // "$" alone does not say which dollar
        Crown = Czk | Nok | Sek | Dkk,
        Any = -1,
    }

    /// <summary>The currency next to a number of the answer, with the position of the whole amount; None when there is none or the number is an exchange rate.</summary>
    private static (Currencies Currency, Span Span) CurrencyOf(string text, NumberToken number)
    {
        var end = number.Start + number.Text.Length;   // after the dot of an abbreviation: „500 tys. EUR”
        if (number.Percent || IsExchangeRate(text, number)
            || (number is { DecimalPlaces: 0, Text.Length: 4, Value: >= 1900 and <= 2100 } && YearWordBefore().IsMatch(Before(text, number.Start))))
        {
            return default;
        }

        if (CurrencyNameAfter().Match(text, end, Math.Min(40, text.Length - end)) is { Success: true } after)
        {
            end = after.Index + after.Length;
            return Read(after, number.Start, end < text.Length && text[end] == ')' && after.ValueSpan.Contains('(') ? end + 1 : end);
        }

        // "500 EUR 290": the currency belongs to the previous number.
        var from = Math.Max(0, number.Start - 40);
        if (CurrencyNameBefore().Match(text, from, number.Start - from) is { Success: true } before && !before.Groups["number"].Success)
        {
            var start = before.Groups["name"].Captures[0].Index;
            return Read(before, start > 0 && text[start - 1] == '(' ? start - 1 : start, end);
        }

        return default;

        // "200 pounds" may be a weight, so in an answer it is not enough to report a wrong currency.
        static (Currencies, Span) Read(Match match, int start, int end) =>
            AmbiguousCurrency().IsMatch(match.Groups["name"].ValueSpan) ? default : (ReadCurrencies(match), new Span(start, end - start));
    }

    /// <summary>"Exchange rate 4.3012": the number looks like a rate and the same line mentions one before it.</summary>
    private static bool IsExchangeRate(string text, NumberToken number)
    {
        if (number is not { DecimalPlaces: >= 2, Multiplier: 1m, Value: < 1000 })
        {
            return false;
        }

        var context = LineBefore(text, number.Start);
        var after = -1;
        foreach (var label in ExchangeRate().EnumerateMatches(context))
        {
            after = label.Index + label.Length;
        }

        if (after < 0)
        {
            return false;
        }

        // The first decimal is the rate. Only a clear continuation of a quote list
        // such as 'EUR 4.25, USD 3.98' can keep that role. The quote date does not count.
        var tail = context[after..];
        var previous = -1;
        foreach (var earlier in EarlierRate().EnumerateMatches(tail))
        {
            var end = earlier.Index + earlier.Length;
            if (QuoteDate().IsMatch(tail[..end])) continue;

            if (previous < 0)
            {
                var prefix = tail[..earlier.Index];
                if (!CurrencyWord().IsMatch(prefix) && !QuoteSide().IsMatch(prefix)) return false;
            }
            else if (!NextRate().IsMatch(tail[previous..earlier.Index]))
            {
                return false;
            }

            previous = end;
        }

        return previous < 0 || NextRate().IsMatch(tail[previous..]);
    }

    private static ReadOnlySpan<char> LineBefore(string text, int position)
    {
        var before = Before(text, position);
        return before[(before.LastIndexOf('\n') + 1)..];
    }

    private static Currencies ReadCurrencies(Match match)
    {
        var found = Currencies.None;
        foreach (Capture name in match.Groups["name"].Captures)
        {
            found |= ReadCurrency(name.ValueSpan);
        }

        return found;
    }

    private static Currencies ReadCurrency(ReadOnlySpan<char> name)
    {
        Span<char> lower = stackalloc char[Math.Min(name.Length, 4)];
        name[..lower.Length].ToLowerInvariant(lower);
        return lower switch
        {
            ['z', 'ł' or 'l', ..] or ['p', 'l', ..] => Currencies.Pln,
            ['€'] or ['e', ..] => Currencies.Eur,
            ['$'] or ['d', 'o', ..] => Currencies.Dollar,
            ['u', 's', ..] => Currencies.Usd,
            ['£'] or ['g', ..] or ['p', 'o', ..] or ['f', 'u', ..] => Currencies.Gbp,
            ['c', 'h', ..] or ['f', ..] => Currencies.Chf,
            ['c', 'z', ..] or ['k', 'č'] => Currencies.Czk,
            ['k', 'o', ..] or ['k', 'r', 'o', ..] => Currencies.Crown,
            ['c', 'a', ..] or ['c', '$'] => Currencies.Cad,
            ['a', 'u', ..] or ['a', '$'] => Currencies.Aud,
            ['h', 'u', ..] => Currencies.Huf,
            ['n', 'o', ..] => Currencies.Nok,
            ['s', 'e', ..] => Currencies.Sek,
            ['d', 'k', ..] => Currencies.Dkk,
            ['¥'] => Currencies.Jpy | Currencies.Other,   // also the yuan
            ['j', ..] or ['y', 'e', ..] => Currencies.Jpy,
            ['u', 'a', ..] or ['h', 'r', 'y', ..] => Currencies.Uah,
            _ => Currencies.Other,
        };
    }

    private static Currencies CurrenciesIn(string text)
    {
        var found = Currencies.None;
        foreach (var name in CurrencyWord().EnumerateMatches(text))
        {
            found |= ReadCurrency(text.AsSpan(name.Index, name.Length));
        }

        return found;
    }

    private sealed partial class SourceText
    {
        private readonly Dictionary<int, Currencies> _currencies = [];
        private Currencies? _mentionedCurrencies;
        private Currencies? _documentCurrencies;
        private List<JsonObject>? _objects;

        /// <summary>All currencies the source mentions.</summary>
        private Currencies MentionedCurrencies => _mentionedCurrencies ??= CurrenciesIn(_values) | Objects().Aggregate(Currencies.None, (all, o) => all | Union(o.Currencies));

        /// <summary>Whether a number of the source can be an amount in this currency. Yes, when nothing is known about its currency.</summary>
        private bool CurrencyFits(NumberToken number, Currencies wanted)
        {
            if (wanted == Currencies.None)
            {
                return true;
            }

            var own = OwnCurrencies(number);
            return own == Currencies.None || (own & wanted) != 0;
        }

        /// <summary>Currencies in which the source may give this number; None when unknown.</summary>
        public Currencies OwnCurrencies(NumberToken number)
        {
            if (!_currencies.TryGetValue(number.Start, out var own))
            {
                own = NearCurrencies(number);
                own = own != Currencies.None ? own
                    : IsExchangeRate(_values, number) ? Currencies.Any
                    : CountedUnit().IsMatch(_values.AsSpan(number.Start + number.Text.Length)) ? Currencies.NotMoney
                    : LabelCurrencies(number.Start) is var labelled and not Currencies.None ? labelled
                    : DocumentCurrencies();
                _currencies[number.Start] = own;
            }

            return own;
        }

        /// <summary>The same for the number that starts at this place of the source.</summary>
        public Currencies CurrenciesAt(int start)
        {
            var (from, to) = (0, Tokens.Count);
            while (from < to)
            {
                var middle = (from + to) / 2;
                (from, to) = Tokens[middle].Start < start ? (middle + 1, to) : (from, middle);
            }

            return from < Tokens.Count && Tokens[from].Start == start ? OwnCurrencies(Tokens[from]) : Currencies.None;
        }

        private Currencies NearCurrencies(NumberToken number)
        {
            var end = number.Start + number.Text.Length;   // after the dot of an abbreviation: „500 tys. EUR”
            var from = Math.Max(0, number.Start - 40);
            var after = RangeAndCurrencyAfter().Match(_values, end, Math.Min(40, _values.Length - end)) is { Success: true } next ? ReadCurrencies(next) : Currencies.None;
            if (CurrencyNameBefore().Match(_values, from, number.Start - from) is not { Success: true } previous)
            {
                return after;
            }

            var before = ReadCurrencies(previous);
            return after == Currencies.None
                // "1,000 EUR 4,300" in text from a PDF: the currency may belong to the previous amount.
                ? previous.Groups["number"].Success ? before | MentionedCurrencies : before
                // "$500 CAD" says which dollar it is, while "PLN 1,230 EUR 290" does not show which amount the currency belongs to.
                : (after & before) != 0 ? after & before : after | before;
        }

        /// <summary>The currency from a JSON key or a neighbouring field, a column header, a "Currency" column, a row label, or "Amount (EUR): 1,230".</summary>
        private Currencies LabelCurrencies(int position)
        {
            var from = Math.Max(0, position - 200);
            if (JsonKey().Match(Text, from, position - from) is { Success: true } key)
            {
                var name = FieldWords(key.Groups["key"].Value).Replace('_', ' ').Replace('-', ' ');
                return Named(name, CurrenciesIn(CurrencyCodeAtEnd().Replace(name, m => m.Value.ToUpperInvariant()))) ?? FieldCurrencies(position, name);
            }

            var row = RowAt(position);
            if (row.Separator == '\0')
            {
                return LabelledCurrency().Match(LineBefore(_values, position).ToString()) is { Success: true } label ? CurrenciesIn(label.Value) : Currencies.None;
            }

            var header = _rows[row.Header];
            var hasHeader = header.Start != row.Start;
            var title = hasHeader ? Cell(header, ColumnOf(row, position)) : "";
            if (AmountInTitle().IsMatch(title))
            {
                return MentionedCurrencies;   // a table without a header: there is another amount above this one
            }

            if (Named(title, CurrenciesIn(title)) is { } titled)
            {
                return titled;
            }

            var columns = new List<(string Name, Currencies Currency)>();
            for (var i = 0; hasHeader && i < header.Cells.Length; i++)
            {
                if (Cell(header, i) is var column && CurrencyField().IsMatch(column) && CurrenciesIn(Cell(row, i).ToUpperInvariant()) is var told and not Currencies.None)
                {
                    columns.Add((column, told));
                }
            }

            if (columns.Count > 0)
            {
                return Choose(columns, title);
            }

            // A row label: "Revenue (EUR)", but not a company called "Euro Trade" or the status "NOK".
            for (var i = 0; i < Math.Min(row.Cells.Length, 3); i++)
            {
                if (LabelWithCurrency().Match(Cell(row, i)) is { Success: true } label)
                {
                    return CurrenciesIn(label.Groups["currency"].Value);
                }
            }

            return Currencies.None;
        }

        /// <summary>The currency from the name of a field or column. "Converted amount" and "baseAmount" are not in the currency of the "currency" field.</summary>
        private Currencies? Named(string name, Currencies currency) =>
            currency != Currencies.None ? currency
            : ExchangeRate().IsMatch(name) || RateField().IsMatch(name) ? Currencies.Any
            : ConvertedField().IsMatch(name) ? MentionedCurrencies
            : null;

        /// <summary>
        /// The currency from the currency fields of one object or row: the one that shares a word with the name of the amount ("paymentCurrency"
        /// and "paymentAmount"), or a field without such a qualifier.
        /// </summary>
        private Currencies Choose(List<(string Name, Currencies Currency)> fields, string amount)
        {
            var words = QualifierWords(amount);
            var matching = fields.FindAll(f => QualifierWords(f.Name).Exists(w => words.Exists(o => w.AsSpan(0, Math.Min(w.Length, 5)).SequenceEqual(o.AsSpan(0, Math.Min(o.Length, 5))))));
            var plain = matching.Count > 0 ? matching : fields.FindAll(f => QualifierWords(f.Name).Count == 0);
            return plain.Count > 0 ? Union(plain) : MentionedCurrencies;
        }

        private static List<string> QualifierWords(string name) =>
            [.. Words().Matches(name).Select(w => w.Value.ToLowerInvariant()).Where(w => w.Length > 2 && !GeneralFieldWord().IsMatch(w))];

        private static Currencies Union(List<(string Name, Currencies Currency)> fields) => fields.Aggregate(Currencies.None, (all, f) => all | f.Currency);

        /// <summary>The currency from the "currency" fields of the JSON object with the number, or of the objects around it.</summary>
        private Currencies FieldCurrencies(int position, string name)
        {
            var objects = Objects();
            var index = objects.FindLastIndexBefore(position);
            while (index >= 0 && objects[index].End < position)
            {
                index = objects[index].Parent;
            }

            for (; index >= 0; index = objects[index].Parent)
            {
                if (objects[index].Currencies.Count > 0)
                {
                    return Choose(objects[index].Currencies, name);
                }
            }

            return Currencies.None;
        }

        /// <summary>JSON objects of the source in the order of their beginnings, with their currency fields. Text around the JSON and truncated JSON are fine.</summary>
        private List<JsonObject> Objects()
        {
            if (_objects is not null)
            {
                return _objects;
            }

            _objects = [];
            var open = new Stack<int>();
            for (var i = Text.IndexOf('{'); i >= 0 && i < Text.Length; i++)
            {
                switch (Text[i])
                {
                    case '{':
                        _objects.Add(new(i, open.TryPeek(out var parent) ? parent : -1) { End = Text.Length });
                        open.Push(_objects.Count - 1);
                        break;
                    case '}' when open.TryPop(out var closed):
                        _objects[closed].End = i;
                        break;
                    case '\n' when Text.AsSpan(i).StartsWith("\n\n\n"):   // what follows is a decoded JSON string, a separate document
                        while (open.TryPop(out var cut))
                        {
                            _objects[cut].End = i;
                        }

                        break;
                    case '"' when JsonString().Match(Text, i) is { Success: true } text:
                        if (open.Count > 0 && text.Groups["value"].Success && CurrencyField().IsMatch(FieldWords(text.Groups["key"].Value).Replace('_', ' '))
                            && CurrenciesIn(text.Groups["value"].Value.ToUpperInvariant()) is var currency and not Currencies.None)
                        {
                            _objects[open.Peek()].Currencies.Add((FieldWords(text.Groups["key"].Value).Replace('_', ' ').Replace('-', ' '), currency));
                        }

                        i += text.Length - 1;
                        break;
                }
            }

            return _objects;
        }

        /// <summary>
        /// All currencies of the document when it says what its amounts are in: "Currency: EUR", "Balance sheet (in EUR)", or at least two amounts with a currency.
        /// </summary>
        private Currencies DocumentCurrencies() =>
            _documentCurrencies ??= CurrencyStatement().IsMatch(_values) || Tokens.Where(t => NearCurrencies(t) != Currencies.None).Take(2).Count() == 2
                ? MentionedCurrencies
                : Currencies.None;
    }

    private sealed record JsonObject(int Start, int Parent)
    {
        public int End { get; set; }

        public List<(string Name, Currencies Currency)> Currencies { get; } = [];
    }

    /// <summary>The last object that starts before this position.</summary>
    private static int FindLastIndexBefore(this List<JsonObject> objects, int position)
    {
        var (low, high) = (0, objects.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = objects[middle].Start < position ? (middle + 1, high) : (low, middle);
        }

        return low - 1;
    }

    // Codes that are also ordinary words ("CAD software", „30 sek.”) only in capitals; "Frank" is a first name, while „franków” is a currency;
    // "euro zone" and „strefa euro” name an area.
    private const string CurrencyNames = @"(?:(?<!\p{L}|(?i:stref)\p{Ll}{1,3}\s)(?:(?i:z[łl](?:ot(?:y|e|ych|ego|ymi|ym))?|pln|euro?(?![\s_-]*(?:zone|area))|usd|dolar(?:y|a|ów|om|ami|ach)?|dollars?|gbp|chf|czk|huf|kč"
        + @"|funt(?:y|a|ów|om|ami|ach)?|pounds?|koron(?:y|a|ę|om|ami|ach)?|kron(?:er|or|e|a)|jen(?:y|a|ów)|yen|hrywn\p{Ll}{1,3})|frank(?:i|a|ów|om|ami|ach)"
        + @"|NOK|SEK|DKK|CAD|AUD|JPY|UAH|CNY|RMB|NZD|RON|BGN|ILS|INR|KRW|BRL|MXN|SGD|HKD|ZAR|AED|RUB|ISK|HRK|RSD|THB)(?!\p{L})|(?<!\p{L})[A-Z]{1,3}\$|(?<![A-Z])\$|[€£¥])";

    private const string Space = @"[ \u00A0\u202F]";

    [GeneratedRegex(CurrencyNames, RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyWord();

    [GeneratedRegex(@"\A(?i:funt|pound|koron|kron)", RegexOptions.CultureInvariant)]
    private static partial Regex AmbiguousCurrency();

    [GeneratedRegex(@"\A[*_]{0,3}" + Space + @"{0,2}[*_]{0,3}\(?(?<name>" + CurrencyNames + @")(?:\s?/\s?(?<name>" + CurrencyNames + "))?", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyNameAfter();

    // Also the first amount of the range "100–200 PLN".
    [GeneratedRegex(@"\A(?:" + Space + @"?(?:[-\u2013\u2014]|do|to)" + Space + @"?\d[\d.,\u00A0\u202F ]{0,15})?[*_]{0,3}" + Space + @"{0,2}[*_]{0,3}\(?(?<name>" + CurrencyNames
        + @")(?:\s?/\s?(?<name>" + CurrencyNames + "))?", RegexOptions.CultureInvariant)]
    private static partial Regex RangeAndCurrencyAfter();

    // "Q4 USD 500": the digit before the currency is not an amount here.
    [GeneratedRegex(@"(?:(?<number>(?<!\p{L}\d{0,3})\d)" + Space + "*(?:" + ScaleWord + ")?" + Space + "*)?(?<name>" + CurrencyNames + @")(?:\s?/\s?(?<name>" + CurrencyNames
        + @"))?[)\]]?[*_]{0,3}:?[*_]{0,3}" + Space + @"{0,2}[*_]{0,3}[-+\u2212\u2013]?" + Space + @"?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyNameBefore();

    [GeneratedRegex(@"(?<!\p{L})(?:w|we|rok|roku|in|since|year|fy)\s+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YearWordBefore();

    [GeneratedRegex(@"(?<!\p{L})(?:kurs(?:y|u|em|ie|ów)?|(?:exchange|fx|conversion)\s*rates?|nbp)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExchangeRate();

    [GeneratedRegex(@"(?<![\d.,])\d{1,3}[.,]\d+(?!\d|[.,]\d)")]
    private static partial Regex EarlierRate();

    private const string RateSide = @"(?i:kupno|sprzedaż|bid|ask)";

    [GeneratedRegex(@"(?<!\p{L})" + RateSide + @"\s*:?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex QuoteSide();

    [GeneratedRegex(@"\A\s*(?:" + CurrencyNames + @")?\s*[,;/]\s*(?:" + CurrencyNames + "|" + RateSide + @")\s*:?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NextRate();

    [GeneratedRegex(@"(?<!\p{L})(?:z|za|dnia|dn\.|na|on|as\s+of|for)\s+(?:\d{1,2}\.\d{2}|\d{1,2}\.(?:19|20)\d{2})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuoteDate();

    [GeneratedRegex(@"(?<!\p{L})(?:koszt|cena|kwota|suma|rata|wadium|opłata|saldo|wartość|razem|do\s+zapłaty|cost|price|amount|total|fee|deposit|balance|charge)[\s*_:=(]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PriceLabel();

    [GeneratedRegex(@"\A\W*(?:rates?|mid|bid|ask)\W*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RateField();

    [GeneratedRegex(@"(?<!\p{L})(?:przelicz|równowart|bazow|krajow|base|convert|local|home|equivalent|functional|reporting)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConvertedField();

    [GeneratedRegex(@"(?<!\p{L})(?:walut\p{Ll}*|wal\.|currency|currencies|ccy|curr)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyField();

    // Words that do not say which amount is meant.
    [GeneratedRegex(@"\A(?:walut\p{Ll}*|wal|currency|currencies|ccy|curr|kod|code|iso|symbol|name|nazwa|kwot\p{L}*|warto\p{L}*|amounts?|values?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneralFieldWord();

    [GeneratedRegex(@"(?<!\p{L})(?:nok|sek|dkk|cad|aud|jpy|uah|cny|nzd|ron|bgn)\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyCodeAtEnd();

    [GeneratedRegex(@"\G""(?<key>(?:[^""\\\n]|\\.)*)""(?:\s*:\s*""(?<value>(?:[^""\\\n]|\\.)*)"")?")]
    private static partial Regex JsonString();

    // "Net 1,000 EUR", but not "2025 (EUR)".
    [GeneratedRegex(@"(?<![\d.,])(?!(?:19|20)\d\d(?!\d))\d[\d.,\u00A0\u202F ]*" + CurrencyNames, RegexOptions.CultureInvariant)]
    private static partial Regex AmountInTitle();

    [GeneratedRegex(@"\p{L}[^\n]*?(?:[(\[]\s*(?:w\s+|in\s+)?(?<currency>" + CurrencyNames + @")[^()\[\]]{0,10}[)\]]|(?<!\d)[\s,](?<currency>" + CurrencyNames + @"))\W*\z", RegexOptions.CultureInvariant)]
    private static partial Regex LabelWithCurrency();

    [GeneratedRegex(@"[(\[]\s*(?:w\s+|in\s+)?" + CurrencyNames + @"[^()\[\]]{0,10}[)\]]\s*[:=]?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex LabelledCurrency();

    [GeneratedRegex(@"\A" + Space + @"?(?:szt\p{Ll}*|kg|km|m[²2³3]|cm|mm|kWh|MWh|litr\p{Ll}*|osób|osoby|os\.|godz\p{Ll}*|h|min|dni|pkt|pcs|pieces|units|items|people|days|hours)(?![\p{L}\d])", RegexOptions.CultureInvariant)]
    private static partial Regex CountedUnit();

    // Also a bracket in a title: "Account summary (GBP)", „Bilans (w tys. zł)”.
    [GeneratedRegex(@"\((?:w\s+|in\s+)?(?:(?:tys\.?|mln|thousands?|millions?|k|m)\s+)?" + CurrencyNames + @"\)|(?<!\p{L})(?i:walut\p{Ll}*|currency|ccy|kwoty|wartości|dane|amounts|figures|values)(?!\p{L})(?:[^.\n]|(?<=(?<!\p{L})(?:tys|mln|mld|U|S))\.){0,30}?" + CurrencyNames, RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyStatement();
}

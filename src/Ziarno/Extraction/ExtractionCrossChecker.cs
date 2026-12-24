using System.Globalization;
using Ziarno.Polish;

namespace Ziarno.Extraction;

/// <summary>Severity of an issue found by deterministic cross-validation of an extraction (<see cref="ExtractionCrossChecker{T}"/>).</summary>
public enum CrossCheckSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>Fail-closed cross-validation result (no rules or no input data never gives <see cref="Pass"/>).</summary>
public enum CrossCheckStatus
{
    /// <summary>Not checked, for example a stored report without this field. Never returned by a check.</summary>
    Unknown = 0,

    /// <summary>All rules were evaluated on complete data and found no errors.</summary>
    Pass = 1,

    /// <summary>At least one rule found a factual or arithmetic contradiction (for example net + VAT != gross).</summary>
    Fail = 2,

    /// <summary>The object, the rules or required input data are missing; the result must not be marked as consistent.</summary>
    InsufficientData = 3,
}

/// <summary>A single cross-validation issue.</summary>
public sealed record CrossCheckIssue(
    string RuleName,
    string Field,
    string Message,
    CrossCheckSeverity Severity = CrossCheckSeverity.Error,
    bool MissingData = false);

/// <summary>Complete report from deterministic cross-validation.</summary>
public sealed record CrossCheckReport
{
    public CrossCheckReport(CrossCheckStatus status, int rulesEvaluated, IReadOnlyList<CrossCheckIssue> issues)
    {
        if (status == CrossCheckStatus.Unknown || !Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown CrossCheckStatus value.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(rulesEvaluated);
        ArgumentNullException.ThrowIfNull(issues);
        var copy = new CrossCheckIssue[issues.Count];
        for (var i = 0; i < issues.Count; i++)
        {
            copy[i] = issues[i] ?? throw new ArgumentException("An Issues element must not be null.", nameof(issues));
        }

        Status = status;
        RulesEvaluated = rulesEvaluated;
        Issues = Array.AsReadOnly(copy);
    }

    public CrossCheckStatus Status { get; }

    public int RulesEvaluated { get; }

    public IReadOnlyList<CrossCheckIssue> Issues { get; }

    /// <summary>Whether the document passed all rules without errors or missing data.</summary>
    public bool Passed => Status == CrossCheckStatus.Pass;

    /// <summary>Whether the report contains at least one issue with severity <see cref="CrossCheckSeverity.Error"/>.</summary>
    public bool HasErrors => Issues.Any(static i => i.Severity == CrossCheckSeverity.Error);

    /// <summary>Whether at least one rule reported missing required input data.</summary>
    public bool HasMissingData => Issues.Any(static i => i.MissingData);

    /// <summary>
    /// Converts the report to a list of <see cref="ExtractionIssue"/> that can be used directly with
    /// <see cref="StructuredExtraction.ExtractAsync{T}"/> (which asks a model for a second opinion on errors or missing data).
    /// </summary>
    public IReadOnlyList<ExtractionIssue> ToExtractionIssues()
    {
        if (Issues.Count == 0)
        {
            return [];
        }

        var result = new ExtractionIssue[Issues.Count];
        for (var i = 0; i < Issues.Count; i++)
        {
            var issue = Issues[i];
            // Missing required data (MissingData) is always a hard fail-closed error, regardless of the rule's chosen severity.
            var level = issue.MissingData
                ? IssueLevel.Error
                : issue.Severity switch
                {
                    CrossCheckSeverity.Info => IssueLevel.Info,
                    CrossCheckSeverity.Warning => IssueLevel.Warning,
                    _ => IssueLevel.Error,
                };
            result[i] = new ExtractionIssue(issue.Field, $"[{issue.RuleName}] {issue.Message}", level);
        }

        return Array.AsReadOnly(result);
    }

    public bool Equals(CrossCheckReport? other) =>
        other is not null
        && Status == other.Status
        && RulesEvaluated == other.RulesEvaluated
        && Issues.SequenceEqual(other.Issues);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Status);
        hash.Add(RulesEvaluated);
        foreach (var issue in Issues)
        {
            hash.Add(issue);
        }

        return hash.ToHashCode();
    }
}

/// <summary>A single deterministic cross-validation rule.</summary>
public interface ICrossCheckRule<in T>
{
    string Name { get; }

    IReadOnlyList<CrossCheckIssue> Evaluate(T value);
}

/// <summary>Factory of <see cref="ExtractionCrossChecker{T}"/> cross-validators.</summary>
public static class ExtractionCrossChecker
{
    public static ExtractionCrossChecker<T> Create<T>() where T : class => new();
}

/// <summary>
/// Deterministic, model-free cross-validator of extracted documents (no model cost, Native AOT, fail-closed).
/// Checks arithmetic consistency (<c>net + VAT = gross</c>, the sum of line items), date order, numeric ranges,
/// required fields and Polish identifiers (<see cref="PolishIds"/>). An empty rule set or missing data never gives
/// <see cref="CrossCheckStatus.Pass"/>. The result can be passed directly to <see cref="StructuredExtraction.ExtractAsync{T}"/>
/// through <see cref="CrossCheckReport.ToExtractionIssues"/>.
/// </summary>
public sealed class ExtractionCrossChecker<T> where T : class
{
    private readonly List<ICrossCheckRule<T>> _rules = [];

    /// <summary>Adds a custom implementation of <see cref="ICrossCheckRule{T}"/>.</summary>
    public ExtractionCrossChecker<T> AddRule(ICrossCheckRule<T> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.Name);
        _rules.Add(rule);
        return this;
    }

    /// <summary>Adds a custom rule given as a function.</summary>
    public ExtractionCrossChecker<T> Custom(string name, Func<T, IReadOnlyList<CrossCheckIssue>> evaluate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(evaluate);
        return AddRule(new DelegateRule(name, evaluate));
    }

    /// <summary>Requires non-empty text in the given field (fail-closed <c>MissingData</c>).</summary>
    public ExtractionCrossChecker<T> RequiredText(string field, Func<T, string?> selector, string? ruleName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(selector);
        var name = ruleName ?? $"required_text:{field}";
        return AddRule(new DelegateRule(name, value =>
            string.IsNullOrWhiteSpace(selector(value))
                ? [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? $"Brak wymaganego pola „{field}”."
                    : $"Required field '{field}' is missing."), CrossCheckSeverity.Error, MissingData: true)]
                : []));
    }

    /// <summary>Requires a value of a value type in the given field (fail-closed <c>MissingData</c>).</summary>
    public ExtractionCrossChecker<T> RequiredValue<TValue>(string field, Func<T, TValue?> selector, string? ruleName = null)
        where TValue : struct
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(selector);
        var name = ruleName ?? $"required_value:{field}";
        return AddRule(new DelegateRule(name, value =>
            selector(value) is null
                ? [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? $"Brak wymaganej wartości pola „{field}”."
                    : $"The required value of field '{field}' is missing."), CrossCheckSeverity.Error, MissingData: true)]
                : []));
    }

    /// <summary>
    /// Verifies the equation <c>|net + VAT - gross| &lt;= tolerance</c> (default 0.01). If any of the three amounts is missing,
    /// the result is <c>MissingData</c> (never <see cref="CrossCheckStatus.Pass"/>).
    /// </summary>
    public ExtractionCrossChecker<T> NetPlusVatEqualsGross(
        string field,
        Func<T, decimal?> netSelector,
        Func<T, decimal?> vatSelector,
        Func<T, decimal?> grossSelector,
        decimal tolerance = 0.01m,
        string? ruleName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(netSelector);
        ArgumentNullException.ThrowIfNull(vatSelector);
        ArgumentNullException.ThrowIfNull(grossSelector);
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        var name = ruleName ?? $"net_plus_vat_equals_gross:{field}";
        return AddRule(new DelegateRule(name, value =>
        {
            var net = netSelector(value);
            var vat = vatSelector(value);
            var gross = grossSelector(value);
            if (net is null || vat is null || gross is null)
            {
                return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? "Brak kompletnych kwot netto, VAT lub brutto do kontroli rachunkowej."
                    : "The net, VAT or gross amount needed for the arithmetic check is missing."), CrossCheckSeverity.Error, MissingData: true)];
            }

            decimal diff;
            try
            {
                diff = Math.Abs((net.Value + vat.Value) - gross.Value);
            }
            catch (OverflowException)
            {
                return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? "Przepełnienie arytmetyczne przy sumowaniu netto i VAT."
                    : "Arithmetic overflow while adding net and VAT."), CrossCheckSeverity.Error)];
            }

            return diff <= tolerance
                ? []
                : [new CrossCheckIssue(name, field,
                    (ZiarnoTexts.Polish
                            ? string.Create(CultureInfo.InvariantCulture, $"Niezgodność rachunkowa: netto ({net.Value:0.00}) + VAT ({vat.Value:0.00}) = {net.Value + vat.Value:0.00} ≠ brutto ({gross.Value:0.00}), różnica {diff:0.00} > tolerancja {tolerance:0.00}.")
                            : string.Create(CultureInfo.InvariantCulture, $"Arithmetic mismatch: net ({net.Value:0.00}) + VAT ({vat.Value:0.00}) = {net.Value + vat.Value:0.00} ≠ gross ({gross.Value:0.00}), difference {diff:0.00} > tolerance {tolerance:0.00}.")),
                    CrossCheckSeverity.Error)];
        }));
    }

    /// <summary>
    /// Verifies that the sum of the document's line items matches the total (<c>|sum(items) - expectedTotal| &lt;= tolerance</c>).
    /// A missing item list, an empty list (with <paramref name="allowEmpty"/> = <see langword="false"/>), a missing item amount
    /// or a missing total gives <c>MissingData</c> (fail-closed).
    /// </summary>
    public ExtractionCrossChecker<T> LineItemsSumEqualsTotal<TItem>(
        string field,
        Func<T, IReadOnlyList<TItem>?> itemsSelector,
        Func<TItem, decimal?> itemAmountSelector,
        Func<T, decimal?> expectedTotalSelector,
        decimal tolerance = 0.01m,
        bool allowEmpty = false,
        string? ruleName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(itemsSelector);
        ArgumentNullException.ThrowIfNull(itemAmountSelector);
        ArgumentNullException.ThrowIfNull(expectedTotalSelector);
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        var name = ruleName ?? $"line_items_sum:{field}";
        return AddRule(new DelegateRule(name, value =>
        {
            var items = itemsSelector(value);
            var expected = expectedTotalSelector(value);
            if (items is null || expected is null || (!allowEmpty && items.Count == 0))
            {
                return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? "Brak pozycji dokumentu lub kwoty łącznej do kontroli sumy."
                    : "The line items or the total amount needed to check the sum are missing."), CrossCheckSeverity.Error, MissingData: true)];
            }

            decimal sum = 0m;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item is null)
                {
                    return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                        ? $"Pozycja nr {i + 1} jest pusta (null)."
                        : $"Line item {i + 1} is empty (null)."), CrossCheckSeverity.Error, MissingData: true)];
                }

                var amount = itemAmountSelector(item);
                if (amount is null)
                {
                    return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                        ? $"Brak kwoty dla pozycji nr {i + 1}."
                        : $"The amount of line item {i + 1} is missing."), CrossCheckSeverity.Error, MissingData: true)];
                }

                try
                {
                    sum += amount.Value;
                }
                catch (OverflowException)
                {
                    return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                        ? "Przepełnienie arytmetyczne przy sumowaniu pozycji."
                        : "Arithmetic overflow while adding line items."), CrossCheckSeverity.Error)];
                }
            }

            decimal diff;
            try
            {
                diff = Math.Abs(sum - expected.Value);
            }
            catch (OverflowException)
            {
                return [new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? "Przepełnienie arytmetyczne przy porównaniu sumy pozycji z kwotą łączną."
                    : "Arithmetic overflow while comparing the sum of line items with the total amount."), CrossCheckSeverity.Error)];
            }

            return diff <= tolerance
                ? []
                : [new CrossCheckIssue(name, field,
                    (ZiarnoTexts.Polish
                            ? string.Create(CultureInfo.InvariantCulture, $"Suma {items.Count} pozycji ({sum:0.00}) nie zgadza się z sumą dokumentu ({expected.Value:0.00}), różnica {diff:0.00} > tolerancja {tolerance:0.00}.")
                            : string.Create(CultureInfo.InvariantCulture, $"The sum of {items.Count} line items ({sum:0.00}) does not match the document total ({expected.Value:0.00}), difference {diff:0.00} > tolerance {tolerance:0.00}.")),
                    CrossCheckSeverity.Error)];
        }));
    }

    /// <summary>Verifies the chronological order of two dates (<c>earlier &lt;= later</c>, for example issue date &lt;= payment due date).</summary>
    public ExtractionCrossChecker<T> DateNotAfter(
        string field,
        Func<T, DateOnly?> earlierSelector,
        Func<T, DateOnly?> laterSelector,
        bool requireBoth = true,
        string? ruleName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(earlierSelector);
        ArgumentNullException.ThrowIfNull(laterSelector);
        var name = ruleName ?? $"date_not_after:{field}";
        return AddRule(new OptionalCapableRule(name, value =>
        {
            var earlier = earlierSelector(value);
            var later = laterSelector(value);
            if (earlier is null || later is null)
            {
                return requireBoth
                    ? ([new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                        ? "Brak jednej lub obu dat wymaganych do kontroli chronologii."
                        : "One or both dates needed for the chronology check are missing."), CrossCheckSeverity.Error, MissingData: true)], true)
                    : ([], false);
            }

            return earlier.Value <= later.Value
                ? ([], true)
                : ([new CrossCheckIssue(name, field,
                    (ZiarnoTexts.Polish
                            ? string.Create(CultureInfo.InvariantCulture, $"Niezgodność dat: {earlier.Value:yyyy-MM-dd} jest późniejsza niż {later.Value:yyyy-MM-dd}.")
                            : string.Create(CultureInfo.InvariantCulture, $"Date mismatch: {earlier.Value:yyyy-MM-dd} is later than {later.Value:yyyy-MM-dd}.")),
                    CrossCheckSeverity.Error)], true);
        }));
    }

    /// <summary>Verifies that a numeric value is within the range <c>[min, max]</c>.</summary>
    public ExtractionCrossChecker<T> NumericRange(
        string field,
        Func<T, decimal?> selector,
        decimal? min = null,
        decimal? max = null,
        bool required = true,
        string? ruleName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(selector);
        if (min is null && max is null)
        {
            throw new ArgumentException("Provide at least one bound (min or max).");
        }

        if (min is { } lo && max is { } hi && lo > hi)
        {
            throw new ArgumentException("The lower bound (min) must not be greater than the upper bound (max).", nameof(min));
        }

        var name = ruleName ?? $"numeric_range:{field}";
        return AddRule(new OptionalCapableRule(name, value =>
        {
            var current = selector(value);
            if (current is null)
            {
                return required
                    ? ([new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                        ? $"Brak wymaganej wartości liczbowej pola „{field}”."
                        : $"The required numeric value of field '{field}' is missing."), CrossCheckSeverity.Error, MissingData: true)], true)
                    : ([], false);
            }

            if ((min is { } m && current.Value < m) || (max is { } x && current.Value > x))
            {
                return ([new CrossCheckIssue(name, field,
                    (ZiarnoTexts.Polish
                            ? string.Create(CultureInfo.InvariantCulture, $"Wartość {current.Value} pola „{field}” wykracza poza dozwolony przedział [{min?.ToString(CultureInfo.InvariantCulture) ?? "-∞"}, {max?.ToString(CultureInfo.InvariantCulture) ?? "+∞"}].")
                            : string.Create(CultureInfo.InvariantCulture, $"Value {current.Value} of field '{field}' is outside the allowed range [{min?.ToString(CultureInfo.InvariantCulture) ?? "-∞"}, {max?.ToString(CultureInfo.InvariantCulture) ?? "+∞"}].")),
                    CrossCheckSeverity.Error)], true);
            }

            return ([], true);
        }));
    }

    /// <summary>Verifies a NIP (Polish tax identification number) with <see cref="PolishIds.IsValidNip"/>.</summary>
    public ExtractionCrossChecker<T> PolishNip(
        string field,
        Func<T, string?> selector,
        bool required = true,
        string? ruleName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(selector);
        var name = ruleName ?? $"polish_nip:{field}";
        return AddRule(new OptionalCapableRule(name, value =>
        {
            var nip = selector(value);
            if (string.IsNullOrWhiteSpace(nip))
            {
                return required
                    ? ([new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                        ? $"Brak wymaganego numeru NIP w polu „{field}”."
                        : $"The required NIP number in field '{field}' is missing."), CrossCheckSeverity.Error, MissingData: true)], true)
                    : ([], false);
            }

            return PolishIds.IsValidNip(nip)
                ? ([], true)
                : ([new CrossCheckIssue(name, field, (ZiarnoTexts.Polish
                    ? $"Nieprawidłowa suma kontrolna lub format numeru NIP w polu „{field}”."
                    : $"Invalid checksum or format of the NIP number in field '{field}'."), CrossCheckSeverity.Error)], true);
        }));
    }

    /// <summary>
    /// Evaluates <paramref name="value"/> with all registered rules. A missing object, no rules, all optional rules skipped for lack
    /// of data, or a <see langword="null"/> result from a faulty rule always returns
    /// <see cref="CrossCheckStatus.InsufficientData"/> (fail-closed).
    /// </summary>
    public CrossCheckReport Evaluate(T? value)
    {
        if (value is null)
        {
            return new CrossCheckReport(
                CrossCheckStatus.InsufficientData,
                0,
                [new CrossCheckIssue("input", "", (ZiarnoTexts.Polish
                    ? "Brak odczytanego obiektu do walidacji krzyżowej."
                    : "There is no extracted object to cross-validate."), CrossCheckSeverity.Error, MissingData: true)]);
        }

        if (_rules.Count == 0)
        {
            return new CrossCheckReport(
                CrossCheckStatus.InsufficientData,
                0,
                [new CrossCheckIssue("configuration", "", (ZiarnoTexts.Polish
                    ? "Brak reguł walidacji krzyżowej — wynik nie może zostać uznany za zweryfikowany."
                    : "There are no cross-validation rules, so the result cannot be considered verified."), CrossCheckSeverity.Error, MissingData: true)]);
        }

        var issues = new List<CrossCheckIssue>();
        var evaluatedActiveRules = 0;
        foreach (var rule in _rules)
        {
            IReadOnlyList<CrossCheckIssue>? found;
            bool checkedAnyValue;
            if (rule is OptionalCapableRule optionalRule)
            {
                (found, checkedAnyValue) = optionalRule.EvaluateWithCoverage(value);
            }
            else
            {
                found = rule.Evaluate(value);
                checkedAnyValue = true;
            }

            if (found is null)
            {
                issues.Add(new CrossCheckIssue(
                    rule.Name,
                    "",
                    (ZiarnoTexts.Polish
                        ? $"Reguła walidacji krzyżowej „{rule.Name}” zwróciła pustą referencję (null) — wynik fail-closed."
                        : $"Cross-validation rule '{rule.Name}' returned a null reference; the result is fail-closed."),
                    CrossCheckSeverity.Error,
                    MissingData: true));
                continue;
            }

            if (checkedAnyValue)
            {
                evaluatedActiveRules++;
            }

            for (var i = 0; i < found.Count; i++)
            {
                var item = found[i];
                if (item is null)
                {
                    issues.Add(new CrossCheckIssue(
                        rule.Name,
                        "",
                        (ZiarnoTexts.Polish
                            ? $"Reguła walidacji krzyżowej „{rule.Name}” zwróciła pusty element uwagi (null) — wynik fail-closed."
                            : $"Cross-validation rule '{rule.Name}' returned a null issue element; the result is fail-closed."),
                        CrossCheckSeverity.Error,
                        MissingData: true));
                }
                else
                {
                    issues.Add(item);
                }
            }
        }

        if (issues.Count == 0 && evaluatedActiveRules == 0)
        {
            issues.Add(new CrossCheckIssue(
                "coverage",
                "",
                (ZiarnoTexts.Polish
                    ? "Żadna z reguł opcjonalnych nie zweryfikowała niepustych danych — wynik nie może zostać oznaczony jako Pass (fail-closed)."
                    : "None of the optional rules verified any non-empty data, so the result cannot be marked as Pass (fail-closed)."),
                CrossCheckSeverity.Error,
                MissingData: true));
        }

        var hasHardFailure = issues.Any(static i => i.Severity == CrossCheckSeverity.Error && !i.MissingData);
        var hasMissingData = issues.Any(static i => i.MissingData);
        var status = hasHardFailure
            ? CrossCheckStatus.Fail
            : hasMissingData
                ? CrossCheckStatus.InsufficientData
                : CrossCheckStatus.Pass;

        return new CrossCheckReport(status, evaluatedActiveRules, Array.AsReadOnly(issues.ToArray()));
    }

    private sealed class DelegateRule(string name, Func<T, IReadOnlyList<CrossCheckIssue>> evaluate) : ICrossCheckRule<T>
    {
        public string Name { get; } = name;

        public IReadOnlyList<CrossCheckIssue> Evaluate(T value) => evaluate(value);
    }

    private sealed class OptionalCapableRule(string name, Func<T, (IReadOnlyList<CrossCheckIssue> Issues, bool CheckedAnyValue)> evaluate) : ICrossCheckRule<T>
    {
        public string Name { get; } = name;

        public IReadOnlyList<CrossCheckIssue> Evaluate(T value) => evaluate(value).Issues;

        public (IReadOnlyList<CrossCheckIssue> Issues, bool CheckedAnyValue) EvaluateWithCoverage(T value) => evaluate(value);
    }
}

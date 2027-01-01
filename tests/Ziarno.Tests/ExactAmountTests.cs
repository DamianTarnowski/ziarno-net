using System.Globalization;
using Ziarno.Extraction;

namespace Ziarno.Tests;

public sealed class ExactAmountTests
{
    private sealed record Totals(decimal? Net, decimal? Vat, decimal? Gross);

    private static CrossCheckReport Invoice(Totals row, decimal tolerance) =>
        ExtractionCrossChecker.Create<Totals>()
            .NetPlusVatEqualsGross("invoice", x => x.Net, x => x.Vat, x => x.Gross, tolerance)
            .Evaluate(row);

    private static CrossCheckReport Lines(decimal?[] lines, decimal total, decimal tolerance) =>
        ExtractionCrossChecker.Create<decimal?[]>()
            .LineItemsSumEqualsTotal<decimal?>("items", x => x, x => x, _ => total, tolerance)
            .Evaluate(lines);

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Compares_the_exact_difference_before_rounding_the_intermediate_total(int sign)
    {
        foreach (decimal tolerance in new[] { 0m, 0.01m, 0.02m })
        foreach (decimal delta in new[] { -1e-27m, 0m, 1e-27m, 0.01m })
        {
            decimal net = sign * 100m;
            decimal tax = sign * (20m + tolerance + delta);
            decimal gross = sign * 120m;
            Assert.Equal(delta, sign * tax - 20m - tolerance);
            bool pass = Math.Abs(tolerance + delta) <= tolerance;
            var expected = pass ? CrossCheckStatus.Pass : CrossCheckStatus.Fail;

            Assert.Equal(pass, !ExtractionChecks.NetVatGross("invoice", net, tax, gross, tolerance).Any());
            Assert.Equal(expected, Invoice(new(net, tax, gross), tolerance).Status);
            Assert.Equal(expected, Lines([net, tax], gross, tolerance).Status);
        }
    }

    [Fact]
    public void Preserves_small_items_when_larger_amounts_cancel()
    {
        foreach (decimal?[] amounts in new decimal?[][]
                 {
                     [100m, 1e-28m, -100m], [100m, -100m, 1e-28m], [-100m, 1e-28m, 100m],
                 })
        {
            Assert.Equal(CrossCheckStatus.Pass, Lines(amounts, 1e-28m, 0m).Status);
            Assert.Equal(CrossCheckStatus.Fail, Lines(amounts, 0m, 0m).Status);
            Assert.Equal(CrossCheckStatus.Pass, Lines(amounts, 0m, 1e-28m).Status);
        }
    }

    [Fact]
    public void Shows_the_amounts_and_the_exact_reason_for_a_mismatch()
    {
        var issue = Assert.Single(ExtractionChecks.NetVatGross("field", 1m, .001m, 1m, 0m));
        Assert.Contains("0.001", issue.Message, StringComparison.Ordinal);
        Assert.Contains("1.00", issue.Message, StringComparison.Ordinal);
        decimal vat = 20.02m + 1e-27m;
        foreach (var result in new[] { Invoice(new(100m, vat, 120m), 0.02m), Lines([100m, vat], 120m, 0.02m) })
        {
            var message = Assert.Single(result.Issues).Message;
            Assert.Contains("120.020000000000000000000000001", message, StringComparison.Ordinal);
            Assert.Contains(" 0.020000000000000000000000001 ", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Keeps_the_two_missing_data_contracts_and_the_amount_limit()
    {
        Assert.Empty(ExtractionChecks.NetVatGross("field", 1m, null, 1m));
        Assert.Empty(ExtractionChecks.NetVatGross("field", null, 1m, 1m));
        Assert.Empty(ExtractionChecks.NetVatGross("field", 1m, 1m, null));
        Assert.Single(ExtractionChecks.NetVatGross("field", 1_000_000_000_001m, 0m, 1_000_000_000_001m));
        Assert.Equal(CrossCheckStatus.InsufficientData, Invoice(new(1m, null, 1m), 0.01m).Status);
        Assert.Equal(CrossCheckStatus.InsufficientData, Lines([1m, null], 1m, 0m).Status);
    }

    [Fact]
    public void Keeps_overflow_failures_and_evaluates_each_selected_item_only_once()
    {
        var seen = new List<decimal>();
        var check = ExtractionCrossChecker.Create<decimal[]>()
            .LineItemsSumEqualsTotal<decimal>("items", x => x, x => { seen.Add(x); return x; }, _ => 0m, 0m);
        Assert.Equal(CrossCheckStatus.Fail, check.Evaluate([decimal.MaxValue, 1m, -1m]).Status);
        Assert.Equal(new[] { decimal.MaxValue, 1m }, seen);
        foreach (var report in new[]
                 {
                     Lines([decimal.MaxValue], decimal.MinValue, decimal.MaxValue),
                     Invoice(new(decimal.MaxValue, 0m, -0.1m), decimal.MaxValue),
                 })
        {
            Assert.Equal(CrossCheckStatus.Fail, report.Status);
            var issue = Assert.Single(report.Issues);
            Assert.False(issue.MissingData);
            Assert.True(issue.Message.Contains("overflow", StringComparison.OrdinalIgnoreCase)
                || issue.Message.Contains("Przepełnienie", StringComparison.Ordinal), issue.Message);
        }
        Assert.Equal(CrossCheckStatus.Fail, Invoice(new(decimal.MaxValue, 1m, 1m), decimal.MaxValue).Status);
        Assert.Equal(CrossCheckStatus.Pass, Lines([decimal.MaxValue, -0.4m, -0.4m, 0.8m], decimal.MaxValue, 0m).Status);
        Assert.Equal(CrossCheckStatus.Fail, Lines([decimal.MaxValue, 0.4m], decimal.MaxValue, 1m).Status);
        Assert.Equal(CrossCheckStatus.Fail, Invoice(new(decimal.MinValue, -0.1m, decimal.MinValue), 1m).Status);
        Assert.Equal(CrossCheckStatus.Pass, Lines([decimal.MaxValue, decimal.MinValue], 0m, 0m).Status);
    }

    [Fact]
    public void Renders_all_decimal_scales_and_unsigned_coefficient_words()
    {
        foreach (byte scale in Enumerable.Range(0, 29).Select(s => (byte)s))
        foreach (bool negative in new[] { false, true })
        foreach (int word in new[] { 1, int.MinValue, -1 })
        {
            var amount = new decimal(word, word, word, negative, scale);
            var expected = amount.ToString("0.00##########################", CultureInfo.InvariantCulture);
            Assert.Equal(expected, ExactAmounts.AmountText(amount));
        }
    }
}

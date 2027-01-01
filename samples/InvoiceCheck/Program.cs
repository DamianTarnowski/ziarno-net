using Ziarno.Extraction;
using Ziarno.Verification;
using static Status;

// This template identifies the amount due before we see any proposed value.
const string DueLine = "Amount due: EUR 120.00";
const string Page = "Original estimate: EUR 150.00\n" + DueLine;
var invoice = new Invoice(100m, 20m, 120m, "EUR");
var zeroVat = invoice with { Net = 120m, Vat = 0m };

Console.WriteLine(Page);
Console.WriteLine();
Console.WriteLine($"{"Case",-21} {"Fields",-18} {"Net + VAT",-12} {"Page",-10} Due line");
int failures = 0;
Show("Original", invoice, "Complete", Pass, Pass, Pass);
Show("Zero VAT", zeroVat, "Complete", Pass, Pass, Pass);
Show("Missing VAT", zeroVat with { Vat = null }, "Missing VAT", Skipped, Pass, Pass);
Show("Missing net", invoice with { Net = null }, "Missing net", Skipped, Pass, Pass);
Show("Missing gross", invoice with { Gross = null }, "Missing gross", Skipped, Skipped, Skipped);
Show("Extra precision", invoice with { Gross = 120.001m }, "Extra precision", Skipped, Skipped, Skipped);
Show("Trailing zero", invoice with { Gross = 120.000m }, "Complete", Pass, Pass, Pass);
Show("Two cents over", invoice with { Gross = 120.02m }, "Complete", Pass, Fail, Fail);
Show("Three cents over", invoice with { Gross = 120.03m }, "Complete", Fail, Fail, Fail);
Show("Missing currency", invoice with { Currency = " " }, "Missing currency", Pass, Skipped, Skipped);
Show("Other currency", invoice with { Currency = "TRY" }, "Out of scope", Pass, Skipped, Skipped);
Show("Wrong currency", invoice with { Currency = "USD" }, "Complete", Pass, Fail, Fail);
Show("Estimate as total", new Invoice(125m, 25m, 150m, "EUR"), "Complete", Pass, Pass, Fail);
return failures == 0 ? 0 : 1;

void Show(string name, Invoice item, string expectedFields, Status expectedSum, Status expectedPage, Status expectedLine)
{
    // Require all three amounts, including an explicit zero for VAT, and a currency this template accepts.
    var fields = item switch
    {
        { Net: null } => "Missing net",
        { Vat: null } => "Missing VAT",
        { Gross: null } => "Missing gross",
        _ when !HasCentPrecision(item.Net) || !HasCentPrecision(item.Vat) || !HasCentPrecision(item.Gross) => "Extra precision",
        _ when string.IsNullOrWhiteSpace(item.Currency) => "Missing currency",
        _ when !KnownCurrency(item.Currency) => "Out of scope",
        _ => "Complete",
    };

    var sum = Skipped;
    if (item is { Net: { } net, Vat: { } vat, Gross: { } gross }
        && HasCentPrecision(net) && HasCentPrecision(vat) && HasCentPrecision(gross))
        sum = ExtractionChecks.NetVatGross("invoice", net, vat, gross).Any() ? Fail : Pass;

    // A total can match even when a required input to the calculation is missing.
    var page = CheckTotal(item, Page);
    var line = CheckTotal(item, DueLine);
    Console.WriteLine($"{name,-21} {fields,-18} {sum,-12} {page,-10} {line}");
    if ((fields, sum, page, line) != (expectedFields, expectedSum, expectedPage, expectedLine))
    {
        Console.Error.WriteLine($"{name} expected {expectedFields}, {expectedSum}, {expectedPage}, {expectedLine}.");
        failures++;
    }
}

static bool HasCentPrecision(decimal? value) => value is { } amount && decimal.Round(amount, 2) == amount;
static bool KnownCurrency(string? code) => code is "EUR" or "USD";

static Status CheckTotal(Invoice item, string source)
{
    if (item.Gross is not { } gross || !HasCentPrecision(gross) || !KnownCurrency(item.Currency))
        return Skipped;

    // Verify checks the value and currency. Only the choice of source identifies the role.
    var claim = FormattableString.Invariant($"Amount due: {item.Currency} {gross:0.00}");
    var result = AnswerVerifier.Verify(claim, [source], new() { AllowRounding = false });
    return result.Claims is [{ Kind: ClaimKind.Number, Approximate: false } amount]
        ? (amount.Supported ? Pass : Fail)
        : Unexpected;
}

internal sealed record Invoice(decimal? Net, decimal? Vat, decimal? Gross, string? Currency);
internal enum Status { Pass, Fail, Skipped, Unexpected }

# Check an invoice total

An invoice shows an estimate of EUR 150 and an amount due of EUR 120. Both numbers are on the page. Which one should you pay?

[Program.cs](Program.cs) checks thirteen hand-written records against this short example. It uses only the core Ziarno library. After package restore, the program runs offline without a model, API key or PDF reader.

## Run it

From the repository root with the .NET 11 SDK, run the example against the source tree.

```sh
dotnet run --project samples/InvoiceCheck -c Release
```

For the .NET 10 build, install the .NET 10 runtime and add `--property:ZiarnoTargetFrameworks=net10.0`.

To use the exact Ziarno 1.0.0 package instead, run these commands with a NuGet source that offers it.

```sh
dotnet run --project samples/InvoiceCheck -c Release --property:ZiarnoPackageVersion=1.0.0
dotnet run --project samples/InvoiceCheck -c Release --property:ZiarnoPackageVersion=1.0.0 --property:ZiarnoTargetFrameworks=net10.0
```

## Read the table

| Case | Fields | Net + VAT | Page | Due line |
|---|---|---|---|---|
| Zero VAT | Complete | Pass | Pass | Pass |
| Missing VAT | Missing VAT | Skipped | Pass | Pass |
| Extra precision | Extra precision | Skipped | Skipped | Skipped |
| Trailing zero | Complete | Pass | Pass | Pass |
| Two cents over | Complete | Pass | Fail | Fail |
| Three cents over | Complete | Fail | Fail | Fail |
| Missing currency | Missing currency | Pass | Skipped | Skipped |
| Other currency | Out of scope | Pass | Skipped | Skipped |
| Wrong currency | Complete | Pass | Fail | Fail |
| Estimate as total | Complete | Pass | Pass | Fail |

- **Fields** follows an application rule. This template accepts EUR and USD. A blank code or any other currency (such as TRY) skips both text checks. A bare amount can match a source in a different currency. Net, VAT and gross must each be present and represent whole cents. The sample rejects a fraction of a cent before formatting. It writes accepted totals with two decimal places to avoid ambiguous strings such as `1.250`. An explicit zero counts. Missing VAT skips the sum even if the total appears on the invoice.
- **Net + VAT** uses `ExtractionChecks.NetVatGross`. Its default tolerance includes a difference of 0.02 and rejects 0.03. Calling it directly with missing net or gross yields no issues, and missing VAT counts as zero. Check required fields first.
- **Page** and **Due line** use `AnswerVerifier.Verify` on the gross amount with its currency and `AllowRounding = false`. Even a two-cent change can pass arithmetic and fail the text check. The sample expects exactly one numeric claim and reports `Unexpected` if the verifier skips it.

The verifier checks the amount and currency. The words “Amount due” in the claim do not restrict the search. The application picks the amount-due line from a known template before comparing values. For this template, require complete fields, a passing sum and a match on the due line. The whole-page check illustrates how a correct estimate can pass in the wrong role. No check here validates a tax rate or proves that the net and VAT amounts came from the document.

The program returns zero when all thirteen rows match their expected outcomes, including the deliberate errors. A mismatch prints the expected result and returns 1.

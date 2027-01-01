# Check an answer against its sources

A model that reads the right document can still write 7 days instead of 14, or EUR 1,320 instead of EUR 1,230. `AnswerVerifier` compares the numbers, dates, periods and quotations in an answer with the texts the answer was based on. It runs in your process and does not call a model, so the same input always gives the same result.

```csharp
using Ziarno.Verification;

string[] sources = ["Payment is due within 14 days of delivery. Total: EUR 1,230.00."];
var check = AnswerVerifier.Verify("You have 7 days to pay EUR 1,230.", sources);

Console.WriteLine(!check.NothingChecked && check.AllSupported);   // False
Console.WriteLine(check.Describe());     // 1 of 2 claims are not supported by the sources: 7 days.
```

The amount matches. The deadline is the only unsupported claim. The [AnswerCheck sample](../samples/AnswerCheck/README.md) runs five answers offline.

For an offline comparison with deliberate changes in English and Polish, [run the 24-pair check](../samples/AnswerCheck/README.md#measure-missed-edits).

## Read the result

1. Check `NothingChecked` first. If true, the verifier found no claims to check. `AllSupported` is also true in this case.
2. If `Unsupported` contains claims, compare each flagged value or quotation with the source.
3. If at least one claim was checked and `AllSupported` is true, each checked claim matched a source. Inspect `Claim.Approximate` to identify approximate matches. A match alone cannot establish that the answer used a value correctly.

## What is compared

| In the answer | Accepted in the source |
|---|---|
| Amount or other number: `1,230` | The same value in another notation: `1230.00`, `1 230,00`. A lost or added minus sign is reported unless a word such as "loss" or "owe" explains it |
| Currency of an amount: `EUR 1,230` | The same currency: `1,230.00 €`, or a column, field or heading that names it. If the source does not show the currency of that amount, any currency mentioned in the source is accepted. If the source mentions none, the number alone is enough |
| Rounded number: `about 1.2 million` | A number that rounds to it: `1,234,567`. A multiplier, a decimal part or an approximation word can allow rounding. Set `AllowRounding` to `false` to disable it. "About" next to a period allows a difference of up to 15% |
| Percentage: `18.4%` | Also a fraction from a JSON field: `0.184` |
| Date or time: `4 December 2026`, `9:30` | The same date or time in another notation: `2026-12-04`, `9:30 AM` |
| Period: `14 days`, `fourteen days` | The same length: `two weeks`, `14-day`. A number in a table, CSV or JSON counts when its header or field name gives the unit: `Term (days)`, `duration_months`. Exact matches keep calendar months separate from days |
| Quotation in quotation marks | Words in order in one source. Matching ignores case, line breaks and Markdown formatting. An ellipsis can skip intervening text. |

The default skips most plain integers from 0 to 10 to avoid flagging list numbers. Set `IgnoreSmallIntegers` to `false` to include them. The verifier recognizes many periods written in English or Polish, including short ones such as `7 days`.

For example, `1 month` does not match `30 days`. With rounding enabled, `about 1 month` matches 28 to 33 whole days and sets `Claim.Approximate`. When comparing calendar months with days, the verifier uses an average month of 365.25 / 12 days and a 10% tolerance. Set `AllowRounding` to `false` for exact periods.

## Quotations and nearby numbers

Quoted text needs at least three letters to count as a quotation. A quotation of up to four words can match an inflected form. For example, Polish `informację handlową` can match `informacja handlowa`. Such a match sets `Claim.Approximate` to `true`.

By default, a number in a sentence with a quotation can match elsewhere in the sources considered for that sentence. Set `NumbersInQuotedFragment` to `true` to require a match inside a source passage located for a quotation in that sentence. An inflected match alone provides no such passage.

## Numbered sources

With the default `RespectCitations` setting, `[1]` refers to the first source, `[2]` to the second, and so on. The verifier uses the valid source numbers in each sentence. Set `RequireValidCitedSource` to `true` to flag claims when the sentence cites sources and **none** of those numbers exist.

`Verify` numbers the entries in `sources`. **`VerifyPages` treats all pages as one source.** A citation such as `[2]` refers to a second source, even when the document has two pages. With `RequireValidCitedSource` enabled, citing only `[2]` will flag the claim in this single document.

Suppose page 1 lists EUR 550 for delivery and page 2 lists EUR 680 for printing. Checking `Delivery costs EUR 680 [1]` against the whole document can match EUR 680 on page 2. `Claim.Page` tells you where the verifier found the value. To check a specific service, first select its page or column from the question. The [two-column example](../samples/DocumentCheck/TwoColumns.cs) demonstrates this for a fixed layout.

Suppose source 1 says `Total 42` and source 2 says `Total 88`. The table shows how each citation affects the claim `Total 42`.

| Citation | Default | `RequireValidCitedSource = true` |
|---|---|---|
| None | Supported | Supported |
| `[1]` | Supported | Supported |
| `[2]` | Unsupported | Unsupported |
| `[9]` | Supported, checks all sources | Unsupported |
| `[1] [9]` | Supported | Supported |

Both settings allow uncited sentences. A valid citation can coexist with an invalid one.

For an answer built from tool results, pass `AnswerVerifier.ToolResults(messages)` as the sources. For a document with pages, `VerifyPages` also says on which page each claim was found.

## What it does not catch

- **Swapped roles.** If the source lists EUR 950 in rent and EUR 650 as a deposit, the same amounts in reverse roles can pass.
- **Missing context.** The source `7` alone can support `Termin to 7 dni` (“The deadline is 7 days”). A bare amount can also match a currency the source never specifies.
- **Skipped expressions.** The Polish phrase `jeden rok kalendarzowy` (“one calendar year”) can produce no claim at all.
- **Meaning.** A changed name, an omitted negation or a wrong unit such as kilograms instead of metres can leave the checked numbers intact.

### Two checks to run separately

A correct number can still be the wrong total. [InvoiceCheck](../samples/InvoiceCheck/README.md) checks whether all inputs are present, adds net and tax, then looks for the total on the amount-due line. An estimate elsewhere on the page passes two of those checks.

A supported sentence can also leave out half the answer. [EvidenceCoverage](../samples/EvidenceCoverage/README.md) starts with two passages selected in advance and reports the first search result that contains each passage. The price can have support even when the reader never saw the payment terms.

## When a claim is not supported

Use `Claim.Start` to highlight a claim in the answer. A calculated total can be absent from the source even when its components are present. The example below uses the same `using Ziarno.Verification;` directive as the first example.

```csharp
var sum = AnswerVerifier.Verify(
    "EUR 10,650 in total: EUR 9,400 of salary and a EUR 1,250 bonus.", ["Salary: EUR 9,400\nBonus: EUR 1,250"]);

Console.WriteLine(sum.Unsupported.Single().Calculation);   // 9,400 + 1,250
```

The total remains unsupported. `Calculation` suggests how the model could have obtained it. The verifier checks signs and currencies when looking for sums, differences, shares and percentage changes. The operands must appear in the source and either appear in the answer too or share a source row.

Show the calculation for review. In a study of 336 answers from three models about 20 invented documents, the verifier found a calculation for 77 of 98 flagged numbers. It also found one for 32 of 4,072 deliberately altered numbers.

If the check is wrong in your documents, please [report it](https://github.com/DamianTarnowski/ziarno-net/issues) with the sentence and the fragment of the source, with names and amounts changed.

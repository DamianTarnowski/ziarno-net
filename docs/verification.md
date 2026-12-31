# Check an answer against its sources

A model that reads the right document can still write 7 days instead of 14, or EUR 1,320 instead of EUR 1,230. `AnswerVerifier` compares the numbers, dates, periods and quotations in an answer with the texts the answer was based on. It runs in your process and does not call a model, so the same input always gives the same result.

```csharp
using Ziarno.Verification;

string[] sources = ["Payment is due within 14 days of delivery. Total: EUR 1,230.00."];
var check = AnswerVerifier.Verify("You have 7 days to pay EUR 1,230.", sources);

Console.WriteLine(check.AllSupported);   // False
Console.WriteLine(check.Describe());     // 1 of 2 claims are not supported by the sources: 7 days.
```

The [AnswerCheck sample](../samples/AnswerCheck/README.md) runs five answers offline.

## What is compared

| In the answer | Accepted in the source |
|---|---|
| Amount or other number: `1,230` | The same value in another notation: `1230.00`, `1 230,00`. A lost or added minus sign is reported unless a word such as "loss" or "owe" explains it |
| Currency of an amount: `EUR 1,230` | The same currency: `1,230.00 €`, or a column, field or heading that names it. If the source does not show the currency of that amount, any currency it mentions is accepted. If it mentions none, the number alone is enough |
| Rounded number: `about 1.2 million` | A number that rounds to it: `1,234,567`. Without "about" or "million" the number must match exactly. "About" next to a period allows a difference of up to 15% |
| Percentage: `18.4%` | Also a fraction from a JSON field: `0.184` |
| Date or time: `4 December 2026`, `9:30` | The same date or time in another notation: `2026-12-04`, `9:30 AM` |
| Period: `14 days`, `fourteen days` | The same length: `two weeks`, `14-day`. A number in a table, CSV or JSON counts when its header or field name gives the unit: `Term (days)`, `duration_months`. Days are not converted to months |
| Quotation in quotation marks | The same words in the same order. Letter case, line breaks and Markdown marks do not matter |

Whole numbers up to 10 are skipped unless they are a period, because list numbers and phrases such as "2 options" would cause many false alarms. Set `IgnoreSmallIntegers` to `false` to check them too. Number and period words are recognized in English and Polish.

## Numbered sources

If the answer refers to its sources as `[1]` and `[2]`, a sentence is checked only against the sources it cites. The numbers follow the order of the list. `RequireValidCitedSource` also reports a claim whose citation points to a source that does not exist.

For an answer built from tool results, pass `AnswerVerifier.ToolResults(messages)` as the sources. For a document with pages, `VerifyPages` also says on which page each claim was found.

## What it does not catch

The check answers one question: does this value or quotation occur in the source? It does not read the sentence. These errors pass:

- The right number in the wrong role, for example rent and deposit exchanged, when both amounts are in the source.
- A wrong unit next to a correct number, except for units of time and currencies.
- A wrong currency when the source does not say what its amounts are in.
- A wrong name, or a missing "not".
- An answer without numbers and quotations. `AllSupported` is then `true`, and `NothingChecked` tells you that nothing was confirmed.

Use it to stop answers with invented values, not as proof that an answer is correct.

## When a claim is not supported

`check.Unsupported` lists the claims with their position in the answer, so that you can highlight them. The application decides what happens next: show the answer with a warning, ask the model again with the list of unsupported claims, or send it to a person.

A model often adds or subtracts numbers from the source. Its result is not in the source, so it is reported, but the claim then has a `Calculation`:

```csharp
var sum = AnswerVerifier.Verify(
    "EUR 10,650 in total: EUR 9,400 of salary and a EUR 1,250 bonus.", ["Salary: EUR 9,400\nBonus: EUR 1,250"]);

Console.WriteLine(sum.Unsupported.Single().Calculation);   // 9,400 + 1,250
```

Sums, differences, shares and percentage changes are recognized, and their sign and currency have to match. The numbers used must be in the source, and either in the answer too or together in one row of the source. The code does not know whether the model used the right ones, so show the calculation to the reader instead of treating the number as confirmed. We tried this on 336 answers of three models to questions about 20 invented documents. 77 of the 98 reported numbers got a calculation, and so did 32 of 4,072 numbers that we had changed on purpose.

If the check is wrong in your documents, please [report it](https://github.com/DamianTarnowski/ziarno-net/issues) with the sentence and the fragment of the source, with names and amounts changed.

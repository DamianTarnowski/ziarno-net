# Did the search return both pieces of evidence?

A customer asks how much delivery costs and when payment is due. The offer gives the price. An amendment sets the deadline. If the first two results both contain the offer, the reader has only half the evidence.

[Program.cs](Program.cs) uses a fixed list of invented search results. The example runs offline after package restore. It needs only the core Ziarno library, with no model, API key or search service.

## Run it

From the repository root with the .NET 11 SDK, run the source version on .NET 11. For the second command, install the .NET 10 runtime too.

```sh
dotnet run --project samples/EvidenceCoverage -c Release
dotnet run --project samples/EvidenceCoverage -c Release --property:ZiarnoTargetFrameworks=net10.0
```

To check the same program against the exact Ziarno 1.0.0 package, use a NuGet source that offers it.

```sh
dotnet run --project samples/EvidenceCoverage -c Release --property:ZiarnoPackageVersion=1.0.0
dotnet run --project samples/EvidenceCoverage -c Release --property:ZiarnoPackageVersion=1.0.0 --property:ZiarnoTargetFrameworks=net10.0
```

## Read the table

`Top` limits how many results the reader receives. Each rank is the first position of a qualifying passage, starting at 1. A dash means it was missing from the selection.

| Selection | Top | Price rank | Terms rank | Covered |
|---|---:|---:|---:|---:|
| Duplicate | 2 | 1 | – | 1/2 |
| Wrong page | 3 | 1 | – | 1/2 |
| All four | 4 | 1 | 4 | 2/2 |
| Reordered | 2 | 1 | 2 | 2/2 |

Compare **Duplicate** and **Reordered**. Moving the amendment up gives the reader both facts at the same limit. The last two lines check the price alone. It has support in either selection, even though the sentence leaves out the deadline.

## What the sample checks

The application defines the required passages in advance. It matches the order, document and page before asking `AnswerVerifier.LocateQuote` to find the full quotation in **one** result. A line break is fine. A prefix, two separate pieces or the same wording in another order cannot satisfy the requirement. Repeated hits consume slots but only the first matching rank counts.

By default, the locator needs at least three letters in a quotation. This sample rejects shorter excerpts up front. It also rejects empty checklists, invalid locations, ellipses and duplicate requirements at the same location after normalizing case and whitespace. The locator itself can work with ellipses.

Coverage measures how much of a known checklist reached the reader. `AnswerVerifier.Verify` checks claims actually present in a text. Neither measure establishes whether the text answered every part of the question. See [checking answers](../../docs/verification.md) and [checking required invoice fields](../InvoiceCheck/README.md).

The process returns 0 when all nine selections, both price checks and the checklist controls behave as expected. A failed self-check returns 1.

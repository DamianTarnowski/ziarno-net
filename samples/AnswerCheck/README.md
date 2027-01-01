# Five answers, four with an error

[Project](../../README.md) · [Source](Program.cs) · [What the check covers](../../docs/verification.md) · [Tests](../../tests/Ziarno.Tests/)

The five examples share an invoice, a contract and a balance record. The answers cite the first two sources. The program compares numbers, periods, dates and quotations with the cited sources. It does not call a model and needs no key.

## Run it

This project uses the source tree. Use the .NET 11 SDK. From the repository root, run these two commands in the same terminal.

1. `cd samples/AnswerCheck`
2. `dotnet run`

Four of the five answers are reported: 7 days instead of 14, 7 months instead of three, a wrong date with a wrong amount, and a quotation that is not in the contract.

## Measure missed edits

Run `dotnet run -- --measure` in this directory to check [24 pairs of texts](CheckSet.cs). The first table identifies each pair by its position in the file, starting at 1. The second counts transitions separately for each group. Both tables use tabs between columns.

| Original | Edited | Interpretation |
|---|---|---|
| supported | warning | A new warning appeared after the edit. |
| supported | supported | The verifier checked both texts but missed the change. |
| warning | any outcome | The control itself triggered a warning. Inspect that case before interpreting the change. |
| no claims | any outcome | No claim was recognized in the control. |
| supported | no claims | The edit removed the last recognized claim. |

The controls include equivalent dates, amounts and deadlines written in another form. Four pairs exchange values between two roles. Both values still occur in the document. Four more test coverage with small numbers or details outside the verifier's scope.

The unit is the complete text. A warning can concern a different part of a sentence. To inspect one row, compare it with the corresponding entry in the source file. These deliberate edits demonstrate specific behaviors, not the error rate of answers from a model.

## Break it

Change an answer or a source in [Program.cs](Program.cs) and run it again. Try exchanging two correct amounts: the check does not notice, because both are in the source. The [guide](../../docs/verification.md#what-it-does-not-catch) lists the other errors it cannot see.

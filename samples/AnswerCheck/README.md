# Five answers, four with an error

[Project](../../README.md) · [Source](Program.cs) · [What the check covers](../../docs/verification.md) · [Tests](../../tests/Ziarno.Tests/AnswerVerifierDurationTests.cs)

An assistant answered a question about an invoice and a contract. Every answer sounds right. The program compares the numbers, periods, dates and quotations with the two documents and one tool result. It does not call a model and needs no key.

## Run it

This project uses the source tree. Use the .NET 11 SDK. From the repository root, run these two commands in the same terminal.

1. `cd samples/AnswerCheck`
2. `dotnet run`

Four of the five answers are reported: 7 days instead of 14, 7 months instead of three, a wrong date with a wrong amount, and a quotation that is not in the contract.

## Break it

Change an answer or a source in [Program.cs](Program.cs) and run it again. Try exchanging two correct amounts: the check does not notice, because both are in the source. The [guide](../../docs/verification.md#what-it-does-not-catch) lists the other errors it cannot see.

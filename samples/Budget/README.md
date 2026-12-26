# One dollar, two timelines

[Project](../../README.md) · [Source](Program.cs) · [Budget rules](../../docs/budgets.md#limit-spending) · [Tests](../../tests/Ziarno.Tests/BudgetTests.cs)

A shop has a daily limit of **USD 1.00**. It has already spent **USD 0.20**. A background export reserves **USD 0.60** for five minutes. Can a caption job reserve another **USD 0.35**?

![A 60 cent reservation expires between minutes four and five. Available funds grow from 20 cents to 80 cents.](timeline.svg)

## Run both cases

This project uses the source tree. Use the .NET 11 SDK. From the repository root, run these two commands in the same terminal.

1. `cd samples/Budget`
2. `dotnet run`

The program runs the real in-memory budget twice. A local clock advances instantly. All amounts are illustrative. The example creates no AI client and needs no credentials. The first package restore can require an internet connection.

If you are evaluating the public package, follow the [0.2.1 upgrade guide](../../docs/upgrading.md) and try the [console examples](../../docs/data-masking.md) directly on NuGet.

## Change the time

Stay in the same directory and pass a whole minute between 0 and 60.

- `dotnet run -- 4` leaves USD 0.20 available. The caption job is refused.
- `dotnet run -- 5` leaves USD 0.80 available. The caption reserves USD 0.35 and settles at USD 0.25.

The first line to compare is **Before the next job**. It comes from `Spent` before the caption job tries to reserve anything. You can observe the expiry even if no new work has arrived.

## Follow the receipt

The last step records the export's actual cost of **USD 0.40**. A receipt can arrive after the estimate has expired. Here is how to reconcile the daily counter.

**Minute 4.** The export still holds USD 0.60. Its receipt replaces the estimate with USD 0.40. The initial USD 0.20 and the export now total **USD 0.60**. The first receipt returns `Settled`.

**Minute 5.** The estimate has already been released. The initial USD 0.20 and caption charge of USD 0.25 total USD 0.45. Adding the full USD 0.40 for the export brings the counter to **USD 0.85**. The first receipt returns `SettledWithoutReservation`.

In both cases the program submits the same receipt once more using the original reservation. The result is `AlreadySettled`. The amount stays the same.

## What survives a restart?

The example exports a reservation and restores it in the same process. `InMemoryLlmBudget` keeps counters in memory and remembers a bounded set of settled IDs. That history is lost at restart. Use a shared, persistent budget store for workers that settle jobs across processes.

A regular call that is still in progress keeps its estimate. The expiry shown here applies after the reservation has been exported. The project opts into the experimental provider API `ZIARNO006` for these operations.

[Implementation](../../src/Ziarno/Budgets/LlmBudget.cs) · [Experimental API policy](../../docs/experimental-apis.md) · [Testing](../../docs/testing.md)

# Costs and budgets

## What a call costs

Ziarno estimates cost from the provider’s usage and a price list. Tool rounds, fallback models chosen by Ziarno and embeddings are included. A single response can omit work done inside the provider. See [Anthropic refusal fallback](providers.md#anthropic) and [interrupted voice responses](providers.md#realtime-voice).

```csharp
using var scope = UsageScope.Begin();

var response = await ai.Chat("assistant").GetResponseAsync(question);

Console.WriteLine(response.GetCost());      // this call, all tool rounds included
Console.WriteLine(scope.TotalCost);         // everything since Begin, also other tasks and embeddings
```

Prices come from two places. `UseKnownPricing: true` turns on a built-in list for common models. A `Pricing` section on a model always wins:

```json
{
  "Ziarno": {
    "Models": {
      "gpt": {
        "Provider": "openai",
        "Model": "gpt-6-luna",
        "Pricing": { "InputPerMillion": 0.1, "CachedInputPerMillion": 0.01, "OutputPerMillion": 0.5 }
      }
    }
  }
}
```

The numbers above are an example, not a current price. Every entry of the built-in list has a `VerifiedAt` date, and providers change prices. Treat the calculated cost as a good estimate and the provider's invoice as the truth. A call to a model without a price has a cost of `null`. The total of a `UsageScope` can only add up the calls that have a price; `UnpricedCalls` tells you how many it left out, so that you do not show 0 as "free".

The built-in list contains global prices, for Azure OpenAI also the EU data zone, and for Gemini 4 Neon, Gemini 4 Hydrogen and Gemini Helium on Vertex also the EU. Regional endpoints often cost more, so any other model with a `Residency` stays without a price until you add your own `Pricing`. The same goes for an OpenAI provider with a regional address, such as `eu.api.openai.com`.

When a price is about to change, put the new one in `Pricing:Changes` with `EffectiveFrom`. Write the offset, for example `2027-01-01T00:00:00Z`, because .NET reads a date without one in the time zone of the server.

## Store usage

Two packages in the 0.3.0 source write the records and count the budget [in PostgreSQL or in a SQLite file](databases.md). To keep records anywhere else, implement `ILlmUsageSink`:

```csharp
builder.Services.AddZiarno(builder.Configuration).AddOpenAI().AddUsageSink<DatabaseUsageSink>();

public sealed class DatabaseUsageSink(IUsageStore store) : ILlmUsageSink
{
    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken) =>
        store.AddAsync(record.Tenant, record.User, record.Task, record.Model, record.InputTokens, record.OutputTokens, record.Cost, cancellationToken);
}
```

A chat call leaves a record for every model round. An answer that broke off or that the user abandoned is recorded as well, because the provider usually charges for it. A round that needed a fallback model or a hedged call can leave more than one record. Retries of the same request do not get their own; usage that the provider reported for them is part of the round's record.

Embeddings, speech, images and videos follow the same rule: usage that the provider reported before an error or a cancellation is recorded and charged, also when Ziarno rejects the answer afterwards.

Ziarno creates one sink and gives it records from many calls at the same time. If it needs a scoped service, such as an EF Core `DbContext`, inject `IServiceScopeFactory` and create a scope for each record. A sink that throws does not break the call. `AddUsageSink<T>` registers the class only as `ILlmUsageSink`. If an endpoint should read the totals as well, keep them in a singleton of their own and inject it into both. Records contain no prompts and no answers.

## Limit spending

A budget needs two things: limits, and a payer for each call.

```csharp
using Ziarno.Budgets;

builder.Services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m, TenantMonthly: 50m, UserDaily: 1m)));
builder.Services.AddSingleton(new BudgetOptions { RequireSubject = true });
```

```csharp
using System.Security.Claims;

app.Use(async (http, next) =>
{
    using var payer = LlmBudget.For(new BudgetSubject(TenantOf(http), http.User.FindFirstValue(ClaimTypes.NameIdentifier)));
    await next(http);
});
```

Each limit uses one currency. The built-in prices use US dollars. Use `Spent(tenant, user, currency)` to read amounts separately.

In 0.2.1, a charge already incurred in a different currency can be kept outside the limit. In the 0.2.2 source, `AlreadyIncurred` bypasses an exhausted amount limit only. A positive estimate or a reservation marked `CostUnknown` with a different currency from an active limit raises `InvalidRequest` with `LlmException.BudgetCurrencyMismatchCode` as its provider code. Reconcile any work already billed with the provider.

The cost of a voice conversation is not known before the first response, so a budget that already counts in another currency refuses the conversation before it connects. Give the model, its fallbacks and the transcription of a voice task prices in the same currency. `MaxSessionCost` adds up the same prices, so a task with this limit needs one currency for the model and its transcription also without a budget.

The provider sends the usage of a spoken answer when the answer ends. If the conversation is closed earlier, for example because the user hangs up while the model is speaking, that last answer has no cost in the usage records, in the budget and in `MaxSessionCost`, although the provider may bill the part it has generated. Compare the totals of voice with the provider's invoice.

Put the middleware after `UseAuthentication`, and use an identifier that does not change, not a display name. A payer without a user has only the limits of the tenant.

Before each request Ziarno reserves an estimated amount, and afterwards it settles the real cost. Calls running at the same time count against the same limit. The reservation is an estimate, so spending can end slightly above the limit, mostly when an answer is longer than expected. Set `MaxOutputTokens` in the task to keep the estimate close. When the limit is reached, the call fails with `LlmErrorKind.BudgetExceeded` before anything is sent, and `LlmException.Budget` tells you which limit it was.

`RequireSubject` makes a call without a payer fail with an `InvalidOperationException`. Without it, a forgotten payer means a call without a limit, which is easy to miss in a background job.

`InMemoryLlmBudget` counts inside one process and starts from zero after a restart. For a budget that survives a restart or is shared by several instances, use [a database](databases.md). With another store, implement `ILlmBudget`: `ReserveAsync` refuses a call over the limit with `LlmBudget.Exceeded(…)`, and `SettleAsync` replaces the reservation with the real cost. For `AlreadyIncurred`, accept a charge in the correct currency even if it exceeds the amount limit. Preserve the currency check for unknown costs too.

A budget does not see the calls to a model without a price; they go through with one warning per model in the log. Check that every paid model has a price. The [experimental](experimental-apis.md) option `RequirePricing` in `BudgetOptions` (`ZIARNO006`) refuses chat and embeddings of models without one. It looks only at calls with a payer, so use it together with `RequireSubject`.

The [experimental](experimental-apis.md) `CompositeLlmBudget` (`ZIARNO006`) puts several budgets together, for example one of the tenant and one of a single case. The tiers are asked in order, and a call has to fit into every one of them. In 0.2.2 a `Monitor` tier reports an exhausted amount or a budget currency mismatch after all enforcing tiers have accepted the reservation. Other errors still propagate.

## Read a pending balance

For a working example, run `cd samples/Budget` from the repository root, followed by `dotnet run`.
Compare **Before the next job** at minutes four and five. The caption job fits only at minute five. After the export receipt, the totals are USD 0.60 and USD 0.85 respectively. Submitting the receipt twice leaves both totals unchanged.

- A normal call keeps its estimate until settlement, even if a time limit passes while it runs.
- For an exported reservation with a time to live, `Spent` releases the estimate at the deadline.
  This applies to the tenant, user and currency views. Reading a counter does not require another job.
- While a hold is active, a restored receipt replaces the original estimate. The pending reservation keeps its original limits, including any unlimited counters.
- A receipt for an expired hold still counts. `SettleDurableAsync` returns `SettledWithoutReservation`
  and charges the full actual cost to counters that still exist for the original period. Submitting the same receipt again within the in-memory history
  returns `AlreadySettled`.

In the 0.2.2 source, an ordinary voice reservation with `CostUnknown` and a zero estimate holds the currency until settlement. When an answer arrives on a later day, its charge follows that day even across a month boundary. A clock correction cannot move the charge behind the latest day observed by the budget. A pending export still belongs to its original periods.

In-memory counters and the bounded duplicate history are local to the current process. Exporting
reservation state alone does not persist that history. The durable reservation API is experimental.

[Walk through the amounts](../samples/Budget/README.md) · [Implementation](../src/Ziarno/Budgets/LlmBudget.cs) · [Boundary tests](../tests/Ziarno.Tests/BudgetTests.cs)

## Background jobs

A batch keeps the payer that was set when you sent it, or the one from `WithBudget` in the options of its requests. All its requests need the same payer. In 0.2.1 a batch submitted without a payer leaves usage records without a tenant. A collector’s current payer or default subject cannot take over that cost. With a budget configured, Ziarno logs a warning.

The payer follows the asynchronous flow, and a job queue breaks that flow. Capture the context when you add the job and restore it when the job runs:

```csharp
var context = ZiarnoContext.Capture();     // while handling the request
// … put it into the in-process queue together with the job …
using var restored = context?.Use();       // in the worker
```

If the job went through an external queue, compare the tenant and user with your own job record before you call `Use()`.

## Batches

Work that can wait up to a day costs half as much through the Batch API of OpenAI or Anthropic:

```csharp
var batch = ai.Batch("summarize");
var job = await batch.SubmitAsync(documents.Select(d => new BatchRequest(d.Id, d.Text)));
// store job.Id, and later, also after a restart:
var status = await batch.GetAsync(jobId);
if (status.HasResults)
{
    var results = await batch.GetResultsAsync(jobId);
}
```

Reading the results writes the usage records and charges the budget. If you read them a second time, pass `recordUsage: false`, so that the cost is not counted twice.

The budget is checked when you submit a batch, but nothing stays reserved while the provider works on it. Several batches sent one after another can therefore cost more together than the limit allows. If that matters, keep your own count of unfinished batches.

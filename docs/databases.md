# Usage and budgets in a database

`InMemoryLlmBudget` forgets everything at a restart and counts inside one process. Two packages keep the same numbers in a database, with a record of every model call next to them. Install the one you need next to the core, in the same version:

```sh
dotnet add package Ziarno.Usage.PostgreSql --version 0.3.0
```

| | `Ziarno.Usage.Sqlite` | `Ziarno.Usage.PostgreSql` |
|---|---|---|
| Use it for | One machine: a desktop application, a tool, a small service | Several instances of an application |
| Records | Written during the call, into a file | Written in the background, in batches |
| When the database is away | The call to the budget fails | Settlements and records wait in memory and are written when it returns |
| Reports | By tenant, model and day | The same, and by user, role, team, function and data class |
| Status | [Experimental](experimental-apis.md), `ZIARNO031` | The reports by user, role, team, function and data class are experimental, `ZIARNO006` |

A record has the tenant, user, task, model, numbers of tokens, cost, duration and result of a call. It has no prompt and no answer.

## PostgreSQL

```csharp
using Ziarno.Budgets;
using Ziarno.Usage.PostgreSql;

builder.Services.AddZiarnoUsagePostgreSql(options => options.ConnectionString = connectionString);
builder.Services.AddZiarnoBudgetPostgreSql(options =>
{
    options.ConnectionString = connectionString;
    options.Limits = new BudgetLimits(TenantDaily: 5m, TenantMonthly: 50m, UserDaily: 1m);
});
builder.Services.AddSingleton(new BudgetOptions { RequireSubject = true });

var app = builder.Build();
await app.Services.GetRequiredService<PostgresUsageSink>().EnsureCreatedAsync();
await app.Services.GetRequiredService<PostgresLlmBudget>().EnsureCreatedAsync();
```

`EnsureCreatedAsync` creates the schema `ziarno_usage` with its tables. Several instances may start at once. When everything exists, it only reads the catalog. The payer of each call comes from `LlmBudget.For`, as described in [Limit spending](budgets.md#limit-spending).

`TenantLimits` returns the limits of one tenant, for example from its plan. `SubjectLimits` does the same asynchronously and also for a single user. A budget that you register yourself, such as `InMemoryLlmBudget`, wins over the one in the database, so remove it. Every instance must use the same `Currency` and `TimeZone`: the tables do not store them.

### Read the costs

```csharp
app.MapGet("/admin/usage/{tenant}", async (string tenant, PostgresUsageSink usage, PostgresLlmBudget budget, CancellationToken cancellationToken) =>
{
    var now = DateTimeOffset.UtcNow;
    var (today, thisMonth) = await budget.SpentAsync(tenant, cancellationToken);
    return new { today, thisMonth, models = await usage.ByModelAsync(tenant, now.AddDays(-30), now, cancellationToken) };
}).RequireAuthorization("admin");
```

`ByTenantAsync` and `ByDayAsync` work the same way. A total has a separate amount for each currency. `CallsWithoutKnownCost` says how many calls have no cost, so that you do not show 0 as "free". `SpentAsync` includes the estimates of calls in progress.

The table `ziarno_usage.llm_usage` is yours to query. Nothing in it is ever deleted for you, so remove old rows when you no longer need them:

```sql
DELETE FROM ziarno_usage.llm_usage WHERE at < now() - interval '13 months';
```

### A role that owns nothing

The application does not need the right to create tables. When something is missing and its role may not create it, `EnsureCreatedAsync` throws an `InvalidOperationException` whose message contains the script for the owner. The same script comes from `GetSchemaScript("app_role")` on both classes, with the rights that the role needs.

A later version of the package may add columns to the usage table. Let the owner run its `GetSchemaScript` before you deploy that version. Without it `EnsureCreatedAsync` throws the `PostgresException` of the refusal (42501), and the log has the command for the owner. An application that catches this error keeps writing records without the new fields, and fills them in without a restart once the owner has run the command.

### When the database is away

- **A reservation** is tried once more, for up to two seconds, and then the model call fails. With `FailOpen` the call goes through without a budget, with a warning in the log. A wrong or missing password, a missing table or a payer that cannot be stored is not an outage, so it is an error also with `FailOpen`.
- **A settlement** does not hold up the answer. It waits in a queue of up to 10,000 entries, and meanwhile its estimate still counts. When the application closes, it gives the queue 8 seconds. What could not be written is in the log with the tenant and the amount, and `Unsettled` counts it.
- **Usage records** wait in memory, 10,000 by default (`Capacity`). Above that they are dropped, and `Dropped` counts them. Closing takes up to 10 seconds.
- **A connection that breaks during COMMIT** leaves the application without an answer. The next attempt first finds out whether the previous one was written, so a cost is charged once and a record is stored once. If the reservation has expired in the meantime, the budget cannot tell; it charges nothing more and reports the amount in the log and in `Unsettled`.

A process that dies loses what was still in its memory. Its reservations stop counting after `ReservationTtl`, 15 minutes by default.

## SQLite

```csharp
using Ziarno.Budgets;
using Ziarno.Usage.Sqlite;

builder.Services.AddZiarnoUsageSqlite(new SqliteUsageOptions { FilePath = "usage.db" });
builder.Services.AddZiarnoBudgetSqlite(new SqliteBudgetOptions { FilePath = "usage.db", Limits = new BudgetLimits(TenantDaily: 5m) });

var app = builder.Build();
await app.Services.GetRequiredService<SqliteUsageSink>().EnsureCreatedAsync();
await app.Services.GetRequiredService<SqliteLlmBudget>().EnsureCreatedAsync();
```

Add `ZIARNO031` to `NoWarn`. Both can share one file, and several processes on one machine can use it. Keep the file on a local disk: SQLite locks do not work reliably on network shares. Read the costs with `GetTotalsAsync`, `ByTenantAsync`, `ByModelAsync`, `ByDayAsync` and `SpentAsync`.

## Delete a user

When an account is deleted, call `AnonymizeUserAsync` on the usage table and on the budget. Records keep the cost, model and time and lose the user, role and team. The counters of the user disappear, and the spending of the tenant stays. Settling a call that was in progress charges the tenant and does not bring the counters back.

The usage record of such a call is a different matter: it is written when the call ends, with the identifier. The same applies to records waiting in the memory of another instance. Stop the calls of the user first, and repeat `AnonymizeUserAsync` after a few seconds.

SQLite keeps old pages in its write-ahead log until nobody is reading the file. `AnonymizeUserAsync` empties the log, but not while a report is running. Repeat the call at a quiet moment.

## Tests

The PostgreSQL package is tested on PostgreSQL 16 and 17. The tests break the connection at chosen moments, before, during and after COMMIT. [How to run them](testing.md#database-tests).

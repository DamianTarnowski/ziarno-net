# Upgrade to Ziarno 1.0.0

[NuGet](https://www.nuget.org/packages/Ziarno/1.0.0) · [Source at v1.0.0](https://github.com/DamianTarnowski/ziarno-net/tree/v1.0.0) · [Full change list](../CHANGELOG.md#100-2027-01-01)

This guide covers the public packages for .NET 10 and .NET 11. Your project should build unchanged. Read the tables for the versions you skip, because some calls behave differently.

## Keep the packages together

1. Set each Ziarno package your application already uses to `1.0.0`. If you use central package management, edit the existing entries in `Directory.Packages.props`.
2. Include `Ziarno.Generators` if you use generated tools. Each provider declares an exact dependency on the core. Resolve any `NU1608` warning before running the application.
3. Restore and rebuild. Run your own checks on each target framework you ship.

For a project with the core and OpenAI provider, run these commands in the application directory. Adjust the package list for [your providers](providers.md).

```sh
dotnet add package Ziarno --version 1.0.0 --no-restore
dotnet add package Ziarno.OpenAI --version 1.0.0 --no-restore
dotnet restore
dotnet build --no-restore
```

## Stability in 1.x

Read the [compatibility policy](compatibility.md). Remove `ZIARNO031` if you use SQLite and remove `ZIARNO006` if the only reason you suppressed it was to write a basic chat provider. Keep narrowly scoped suppressions for the [remaining opt-in APIs](experimental-apis.md). The SQLite database layout is unchanged from 0.3.0.

## Coming from 0.3.0

| If you use | Check after upgrading |
|---|---|
| [A fallback model](configuration.md#retries) | Expect the switch after one retry instead of three. To wait longer for the main model, set `Retry:RetriesWithFallback` to `3`. A task with its own `MaxRetries` is unchanged. |
| GPT-6.2 with instructions | Compare the cost of the first and later calls. The first call writes the instructions to the prompt cache, the next ones read them at the lower rate. |
| [Answer checks](verification.md) | Run your own examples. An answer with a wrong number of days, months or hours is now unsupported. Update tests that compare the text of such a claim: it includes the unit. Check `NothingChecked` before you show "verified". |
| Log alerts | The startup log can contain new warnings about misspelled settings and announced model shutdowns. |

## Coming from 0.2.1

Check these as well. They changed in 0.3.0. There is no 0.2.2 on NuGet: its changes are part of 0.3.0.

| If you use | Check after upgrading |
|---|---|
| [Generated tools](tools.md) | Rebuild them against the matching runtime. Check `float` values and defaults: generated calls use the new `GeneratedAIFunction.NumberResult(float)` overload. |
| [Drafts](experimental-apis.md#your-own-store) | Persist `ToolDraft.ProposalId` for new proposals and keep it absent on older records. Propose the same write twice, then reject the older card. The newer draft must remain pending. |
| [Budgets](budgets.md#limit-spending) | Compare a normal charge and a collected batch in a different currency. An enforcing tier refuses the mismatch, even with `AlreadyIncurred`. A monitoring tier reports it if all enforcing tiers accept the call. |
| [Realtime voice](providers.md#realtime-voice) | Check a session across midnight and on a worker with a different current payer. Read `CostByCurrency` if transcription and conversation prices differ. Keep missing usage separate from zero. |
| [Claude refusal fallback](providers.md#anthropic) | Compare the billed attempts in the usage record with the returned message. A custom provider that reports attempts should replace the entire list on each update. |

## Check without a provider

Run the [budget example](../samples/Budget/README.md) from the source tree or either [masking example](data-masking.md) against the installed package. The [web service guide](getting-started.md#check-startup-without-a-key) also has a local startup check. Calling a model or running live tests can incur a charge.

## Moving a budget to a database

Version 0.3.0 adds [two packages for usage and budgets in a database](databases.md). Nothing changes until you register one. The counters of `InMemoryLlmBudget` are not copied, so the limits of the current day and month start from zero. Remove your registration of `InMemoryLlmBudget`. If you leave it, it wins over the database, whichever is registered first.

## Coming from 0.2.0

Check these as well. They changed in 0.2.1.

| If you use | Check after upgrading |
|---|---|
| [Masking](data-masking.md) | Try a name that also occurs inside an email address. Check phone arrays, JSON escapes and restoration of a numeric value next to a string of digits. Keep a refused document local. |
| [Budgets](budgets.md#read-a-pending-balance) | Read the balance at the expiry of an exported reservation. An expired estimate is released. A late receipt still counts once within the in-memory history. |
| [Batches](budgets.md#background-jobs) | Set the payer when you submit. A batch submitted without one stays outside the collector’s budget. Record usage only on the first read of the results. |
| [Generated tools](tools.md#optional-fields-and-strict-mode) | Check nested fields that can be omitted. Mark a property as required only if the model must supply it. |
| [Drafts and durable runs](experimental-apis.md#your-own-store) | In a concurrent store, override the two-step `RejectAsync` default. Compare `approvalHash` and reject in one update. Preserve renewed leases and resume the same run ID after an uncertain save. |
| [Realtime voice](providers.md#realtime-voice) | Check the order of queued messages when changing Gemini Live settings. Reconcile interrupted turns with the provider’s bill when usage never arrived. |

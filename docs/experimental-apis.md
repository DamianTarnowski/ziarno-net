# Experimental APIs

Some areas are marked with `[Experimental]`. The compiler reports an error with an identifier such as `ZIARNO012` when you use them, and you accept the risk by adding that identifier to `NoWarn`:

```xml
<PropertyGroup>
  <NoWarn>$(NoWarn);ZIARNO012</NoWarn>
</PropertyGroup>
```

The [1.x compatibility policy](compatibility.md) covers the stable API. The following areas remain opt-in for 1.0. A minor release may change their signatures. Check the changelog for the identifier you use. Keep the suppression as close as possible to that code.

The [chat provider contract](writing-a-provider.md) and [SQLite usage records and budgets](databases.md#sqlite) are stable in 1.0. Remove `ZIARNO031` from your suppressions. The core provider methods no longer need `ZIARNO006`. Optional provider hooks still carry their own diagnostics.

| Identifier | Area |
|---|---|
| `ZIARNO006` | Optional provider hooks for batch, speech, moderation, images, token counting and realtime. Also transport helpers, custom store primitives, LiteLLM integration, `CompositeLlmBudget`, [reversible pseudonymization](data-masking.md#restore-a-value-for-the-same-user) and PostgreSQL reports by user, role, team, function or data class |
| `ZIARNO008` | Evidence of AI operations: `Ziarno.Audit`, `Ziarno.Evidence` |
| `ZIARNO009` | Durable journal of tool executions |
| `ZIARNO010` | Drafts of writes that wait for approval outside the conversation |
| `ZIARNO012` | Assistant context: what the user has on the screen, allowed application actions |
| `ZIARNO013` | Saved state of an assistant turn |
| `ZIARNO014` | Usage totals kept in memory |
| `ZIARNO015` | Streams that run in a captured `ZiarnoContext` |
| `ZIARNO017` | Catalog of typed UI widgets a model may fill in |
| `ZIARNO018` | Generation with checks in code and a repair loop |
| `ZIARNO019` | Video generation and narration |
| `ZIARNO022` | Reading the `ToolContext` in a tool that you call yourself, for example in an MCP server |
| `ZIARNO026` | Registry of running AI work, used to stop it before an account is deleted |
| `ZIARNO027` | Recognition of Polish names of people and organizations in text |
| `ZIARNO028` | Checking the results of a batch against the list of its questions before you store them |
| `ZIARNO030` | Managed identity of Azure App Service instead of an API key for Azure OpenAI |
| `ZIARNO033` | Agent runs that survive a restart |

Numbers missing from the table are reserved.

Speech, images and realtime voice use interfaces that Microsoft.Extensions.AI itself marks as experimental (`MEAI001`).

## Your own store

The stores in the package keep data in memory. When you write your own, for example on a database, copy every property of the record you get, also those you do not use. Several of them protect the user:

- `IAgentRunStore` stores a checkpoint and a lease. A save must keep a later lease renewal made during the save. `UntrustedInputExemptTools`, `ToolProtection` (with all its values) and `RequiresWritePolicyVerifier` say how the run was protected when it started. Without the saved list a run that uses exemptions is refused, and without `ToolProtection` a resumed run is not compared with it. The store also has to accept a checkpoint of a run that stays `Running` after a step of the kind `Cancelled`; it carries the cost of an interrupted call. When the user cancels, what has already happened is still saved, and the store gets 10 seconds for it.
- `IToolDraftStore` stores the proposed write. If a draft can be rejected or replaced, implement `IStartableToolDraftStore` as well. Otherwise a draft rejected at the last moment can still be executed. Send `ToolDraft.ApprovalHash` with the card and pass it back to `ExecuteDraftAsync`, so that a click on an old card never executes the version that replaced it. Keep `CreatedAt` at least to the millisecond. Since 0.3.0, store `ProposalId` as well. Preserve a missing value on drafts created before this field existed, so their approval hashes stay valid. If you delete old drafts, count the time from `FinishExecutionAsync` and never delete a draft that is being executed.
- `IRejectableToolDraftStore` has an overload that accepts `approvalHash`. Compare the saved hash and reject the still-pending draft in one conditional update. The default method loads and rejects in separate steps. The [in-memory example](../src/Ziarno/Tools/Drafts/ToolDraft.cs) does both under one lock.
- `IToolExecutionJournal` describes what each method must return in each state, and `InMemoryToolExecutionJournal` is a complete example. Implement `IExistingToolExecutionJournal` as well. Without it a call that was interrupted by a restart always ends as uncertain, and a person has to check what happened. Implement `ReleaseAsync` too; it withdraws a claim whose write did not start, and without it that draft cannot be executed after it is renewed.

## Recover a run after an uncertain save

The runner allows up to two minutes for a step save and ten seconds after cancellation. If the result is unknown, look for the run ID in the exception’s `Data[DurableAgentRunner.RunIdContextKey]`. Resume that ID. A `LeaseContended` result means another worker may still hold the lease. Wait for the lease to expire before trying again. If the result is `ToolExecutionUncertain`, check whether the write took effect before repeating it.

[Lease tests](../tests/Ziarno.Tests/DurableAgentRunLeaseTests.cs) · [Recovery tests](../tests/Ziarno.Tests/DurableAgentRunRecoveryTests.cs) · [Draft tests](../tests/Ziarno.Tests/ToolDraftRejectVersionTests.cs)

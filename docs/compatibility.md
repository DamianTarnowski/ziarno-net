# Compatibility in Ziarno 1.x

The seven runtime packages support .NET 10 and .NET 11. The source generator runs at build time as a .NET Standard 2.0 analyzer. The 1.x line keeps both runtime targets. Choose the [packages](../README.md#packages) you need and use one exact version throughout the application.

## What stays compatible

For each supported target framework, the baseline is the public API shipped in 1.0.0. Within 1.x we preserve the public signatures of stable members, including parameter names, and support applications compiled against an earlier 1.x release. Adding a required member to a stable interface, removing an overload or changing the meaning of an existing configuration key requires a major version.

| Area | Stable surface | What to check when upgrading |
|---|---|---|
| Routing and providers | Task names, provider registration, model selection, the Microsoft.Extensions.AI chat and embedding entry points | Provider availability, price data and accepted model IDs can change independently. |
| Answer checks | `AnswerVerifier`, source and page references, claim support and calculation details | A corrected recognition rule may flag a claim that an older release missed. Test representative documents and inspect `NothingChecked`. |
| Tools | Tool declarations, generated schemas and the public registration and execution APIs without an experimental diagnostic | [Generator diagnostics](../src/Ziarno.Generators/AnalyzerReleases.Shipped.md) are tracked by release. Generated implementation details may change. When rebuilding, use matching package versions. Existing binaries with generated code retain the same compatibility as handwritten code. |
| Usage and budgets | Usage recording, standard budgets and database setup for PostgreSQL and SQLite | Follow any documented schema upgrade. Check that the application points at the upgraded store before resuming traffic. |
| Custom providers | `IZiarnoProvider`, `ProviderContext`, `Types`, `Validate`, `ValidateCredentials`, `CreateChatClient`, `GetChatModelCapabilities` and `CreateEmbeddingGenerator` | Additional provider capabilities may need an [explicit opt-in](experimental-apis.md). |

This table highlights common workflows. The same policy covers other public members without an experimental diagnostic. Methods inherited from a dependency follow that dependency's policy. Types used only in examples are outside the package API.

## What may change

- A patch can correct a calculation, parsing rule, retry condition or provider request. The [changelog](../CHANGELOG.md) covers changes that affect observable behavior, including usage records and cost estimates.
- Experimental members keep their compiler diagnostics. A minor version can revise their signatures. A diagnostic on a type applies to the whole type. A diagnostic on a single member affects that member. Review the [list](experimental-apis.md) before suppressing an identifier.
- Database layout is an implementation detail. An upgrade within 1.x must preserve supported reads, recorded usage, counters and outstanding reservations. Unless the release notes explicitly allow a rolling upgrade, stop writers, back up the store, apply the documented migration and upgrade all instances before resuming writes. Compare the balances to catch configuration mistakes such as starting with an empty file. Restore a backup for a downgrade unless the release supports it.
- A provider can retire a model or change its response. The startup warnings help you find affected configuration. They never select a replacement for you.

## Scope of the document example

The optional [document example](../samples/DocumentCheck/README.md) pins Kadr 1.0.1 and version 1.1.0 of Druk, the Liberation fonts and Skan. Installing Ziarno adds none of these libraries to an application.

## Going from 0.3.0 to 1.0.0

Follow the [upgrade guide](upgrading.md#coming-from-030). SQLite and the basic provider contract now work without suppressing a compiler diagnostic. The [provider sample](../samples/CustomProvider/Program.cs) exercises registration, validation, client reuse and missing credentials without contacting a model.

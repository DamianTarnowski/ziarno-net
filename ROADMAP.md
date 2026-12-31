# Roadmap

This is the current intention, not a promise. The order may change with what users report.

## Available now

The [eight public packages](README.md#packages) support .NET 10 and .NET 11. Two of them keep [usage records and budgets in PostgreSQL or SQLite](docs/databases.md). The [upgrade guide](docs/upgrading.md) covers changes to budgets, tools, drafts and voice in 0.3.0. The [budget sample](samples/Budget/README.md) runs offline.

## Next

- Checking answers in code: whether the numbers, dates, periods and quotations in an answer are in the documents it was based on. The first part is `AnswerVerifier`. What comes next depends on reports of [wrong alarms and missed errors](https://github.com/DamianTarnowski/ziarno-net/issues).
- A public set of answers with known errors, so that anyone can measure how often the check is wrong

Document retrieval and small decision models are not planned for this repository at the moment. Good libraries for both already exist.

## Before 1.0

- Review of the public API with feedback from people who did not write it
- A decision for each [experimental area](docs/experimental-apis.md): stabilize it, move it to its own package or remove it
- A guide for writing a provider
- Google credentials from the metadata server and workload identity federation

## Not planned

- An agent framework with roles, graphs and planning. Ziarno can keep one [run with tools](docs/experimental-apis.md) alive across a restart. Larger workflows belong to your application or to a framework built for them.
- Wrappers around vendor SDKs.

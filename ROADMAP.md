# Roadmap

This is the current intention, not a promise. The order may change with what users report.

## Available now

The [six public packages](README.md#packages) support .NET 10 and .NET 11. The [0.2.1 upgrade guide](docs/upgrading.md) covers changes to masking, budgets, tools and voice. The [budget sample](samples/Budget/README.md) runs offline.

The source for 0.3.0 adds [usage records and budgets in PostgreSQL and SQLite](docs/databases.md). These two packages are not on NuGet yet.

## Next

- Retrieval (RAG) with PostgreSQL: hybrid search, access per tenant, checked quotations
- Small decision models for routing, moderation and inspection of untrusted data

These parts already exist and are used in private applications. They need English documentation, neutral tests and a stable shape before they are published.

## Before 1.0

- Review of the public API with feedback from people who did not write it
- A decision for each [experimental area](docs/experimental-apis.md): stabilize it, move it to its own package or remove it
- A guide for writing a provider
- Google credentials from the metadata server and workload identity federation

## Not planned

- An agent framework with roles, graphs and planning. Ziarno can keep one [run with tools](docs/experimental-apis.md) alive across a restart. Larger workflows belong to your application or to a framework built for them.
- Wrappers around vendor SDKs.

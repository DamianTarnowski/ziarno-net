# Roadmap

This is the current intention, not a promise. The order may change with what users report.

## Next

- Usage records and budgets in PostgreSQL, for applications that run in several instances
- Retrieval (RAG) with PostgreSQL: hybrid search, access per tenant, checked quotations
- Small decision models for routing, moderation and inspection of untrusted data

These parts already exist and are used in private applications. They need English documentation, neutral tests and a stable shape before they are published.

## Before 1.0

- Review of the public API with feedback from people who did not write it
- A decision for each [experimental area](docs/experimental-apis.md): stabilize it, move it to its own package or remove it
- A guide for writing a provider
- A warning at startup about names in the configuration that Ziarno does not know
- Google credentials from the metadata server and workload identity federation

## Not planned

- An agent framework with roles, graphs and planning. Ziarno can keep one [run with tools](docs/experimental-apis.md) alive across a restart. Larger workflows belong to your application or to a framework built for them.
- Wrappers around vendor SDKs.

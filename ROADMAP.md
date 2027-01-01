# Roadmap

The [eight packages](README.md#packages) share one version. The [compatibility policy](docs/compatibility.md) describes the 1.x boundary and the [upgrade guide](docs/upgrading.md) covers the transition from 0.3.0.

## What to try in 1.0

- [Check an answer](docs/verification.md) against documents or tool results. The [24 text pairs](samples/AnswerCheck/README.md#measure-missed-edits) expose both detections and misses.
- [Create and read an order confirmation](samples/DocumentCheck/README.md) using Druk, Kadr and Skan. The libraries belong to the example and can be replaced independently.
- [Write a provider](docs/writing-a-provider.md) with the stable chat and embedding interfaces. Additional provider hooks are [opt-in](docs/experimental-apis.md).
- [Record usage and apply spending limits](docs/databases.md) in a SQLite file or PostgreSQL.

## What would change the next release

1. **Evidence for the right claim.** Finding an amount in the wrong paragraph can let a mistake through. A useful [issue](https://github.com/DamianTarnowski/ziarno-net/issues) includes a short source, an answer, the result and the expected result. Replace private values first. Tests should include correct claims that must still pass.
2. **Document workflows.** Check whether page and quotation positions survive extraction in tables, forms and multi-column text. Keep document parsing out of the core package.
3. **Provider authentication.** Vertex supports credential files and an application-owned token source. For Cloud Run, GKE and workload identity federation, use [the application source](docs/providers.md#google) today. Native handling of additional credential types needs separate tests in the relevant environments.
4. **Experimental features.** Review each [opt-in area](docs/experimental-apis.md) against applications that use it. Changing a diagnostic or promoting a contract requires an upgrade note and a compatibility check.

## Outside the current scope

Applications choose how to retrieve documents, orchestrate agents and approve writes. Provider packages speak HTTP directly. The document sample does not make retrieval, a document store or a provider SDK a prerequisite for using Ziarno.

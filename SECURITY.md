# Security

Please do not open a public issue for a security problem.

Use **Report a vulnerability** on the Security tab of this repository. Only the maintainer can see the report. Describe what an attacker can do, which version you used and how to reproduce it. A small code sample helps most.

You will get an answer as soon as possible, usually within a week. This is a project of one person, so please allow time for a fix before you publish details.

## What counts

Examples of problems worth reporting:

- a tool runs although it was held, not approved, or called with incomplete arguments
- data of one tenant or user reaches another one
- an API key ends up in a log, a trace or an exception message, or prompt text does so outside the cases listed in [Architecture](docs/architecture.md#what-logs-may-contain)
- a budget or a `Sensitive` or `Residency` requirement can be bypassed

A model that follows malicious text is not a vulnerability of the library by itself. It becomes one when Ziarno's documented protection, for example holding writes, does not work.

## Supported versions

Fixes go into the latest version. Older 0.x versions are not patched.

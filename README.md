# Ziarno

[![CI](https://github.com/DamianTarnowski/ziarno-net/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/DamianTarnowski/ziarno-net/actions/workflows/ci.yml)

[Run without a key](#check-an-answer-without-a-key) · [Connect a model](#connect-a-model) · [Packages](#packages) · [Tools](docs/tools.md) · [Documentation](#documentation)

**One named task can use several model providers.** Your .NET application asks for `assistant` or `read-invoice`. Configuration picks the model, fallback order and data residency. Your application sets spending limits. The client in your application is still `IChatClient` from Microsoft.Extensions.AI.

**Release [0.3.0](https://www.nuget.org/packages/Ziarno/0.3.0)** for .NET 10 and .NET 11 keeps usage records and budgets in PostgreSQL or SQLite, so several instances can share one limit. It also fixes tool calls, drafts, voice and the cost of failed answers. [Upgrade from 0.2.x](docs/upgrading.md) · [Changes](CHANGELOG.md#030-2026-12-30) · [Source at v0.3.0](https://github.com/DamianTarnowski/ziarno-net/tree/v0.3.0)

[Follow a request](docs/architecture.md) · [Task configuration](docs/configuration.md) · [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai)

## Check an answer without a key

A model reads your contract and answers with confidence. Did it copy the deadline correctly? Save this as `check.cs` in an empty folder. With the .NET 10 SDK or newer, run `dotnet run check.cs`. There is nothing to clone.

```csharp
#:package Ziarno@0.3.1
using Ziarno.Verification;

string[] sources = ["Payment is due within 14 days of delivery. Total: EUR 1,230.00."];
var check = AnswerVerifier.Verify("You have 7 days to pay EUR 1,230.", sources);
Console.WriteLine(check.Describe());
```

```text
1 of 2 claims are not supported by the sources: 7 days.
```

The amount is accepted in another notation. The period is not. The check compares numbers, dates, periods and quotations with the source texts, without calling a model.

[What it covers and what it misses](docs/verification.md) · [Five answers to run](samples/AnswerCheck/README.md)

## Try a budget without a key

A shop has **one US dollar** for the day. It has spent 20 cents and reserved another 60 for an export. A caption job needs an estimate of 35 cents. What happens if it arrives just as the export reservation expires?

[![The shop has 20 cents available at minute four. When the 60 cent hold expires at minute five, it has 80 cents available.](samples/Budget/timeline.svg)](samples/Budget/README.md)

From the repository root, with the .NET 11 SDK, run the two commands in the same terminal.

1. `cd samples/Budget`
2. `dotnet run`

Compare the two lines labelled **Before the next job**. At minute four the budget refuses the caption. At minute five it can reserve the full amount. Both timelines end with the export receipt arriving twice. The counter changes only once.

The example uses `InMemoryLlmBudget` with an adjustable clock. After package restore the example runs offline. No request goes to a model.

[Change the time](samples/Budget/README.md) · [Source](samples/Budget/Program.cs) · [Budget tests](tests/Ziarno.Tests/BudgetTests.cs) · [Limits and settlement](docs/budgets.md#limit-spending)

## Connect a model

Register the providers you use. Then inject `IZiarno` into the service that handles the task.

```csharp
var config =
    builder.Configuration;
builder.Services
    .AddZiarno(config)
    .AddOpenAI()
    .AddAnthropic();
```

```csharp
var task = "assistant";
var client = ai.Chat(task);
var answer = await client
    .GetResponseAsync(
        "Why let dough rest?");

var alias =
    answer.GetModelAlias();
var cost = answer.GetCost();
Console.WriteLine(
    answer.Text);
Console.WriteLine(alias);
Console.WriteLine(cost);
```

The cost can be unknown. Check for `null` before displaying a total. This example needs both provider keys. For a service that uses only OpenAI, follow [Getting started](docs/getting-started.md).

[Complete program](samples/Quickstart/Program.cs) · [Example settings](samples/Quickstart/appsettings.json) · [Provider setup](docs/providers.md)

<details>
<summary>Show the task and its fallback model</summary>

```json
{
  "Ziarno": {
    "UseKnownPricing": true,
    "Providers": {
      "openai": { "Type": "OpenAI" },
      "anthropic": { "Type": "Anthropic" }
    },
    "Models": {
      "gpt": {
        "Provider": "openai",
        "Model": "gpt-6-luna",
        "Reasoning": "low"
      },
      "claude": {
        "Provider": "anthropic",
        "Model": "claude-haiku-5-5"
      }
    },
    "Tasks": {
      "assistant": {
        "Model": "gpt",
        "Fallback": [ "claude" ]
      }
    }
  }
}
```

</details>

## What it does

- **Routing.** Configuration maps a task to a model, its alternatives and reasoning settings. Startup validation finds incomplete references. A live `CheckAsync` also asks the configured models a short question, which can incur a charge.
- **Retries and fallback.** Retries respect `Retry-After`. The routing policy can move to the next model and temporarily skip one that keeps failing.
- **Cost.** Usage includes tool rounds and embeddings. Per-user and per-tenant limits are checked before dispatch. Several instances can [share a budget in PostgreSQL](docs/databases.md).
- **Tools.** The application chooses which calls can run, which need approval and which tools stay unavailable. It can hold writes after a tool has read untrusted content. The source generator builds JSON schemas at compile time.
- **Answers.** [Check numbers, dates, periods and quotations](docs/verification.md) in an answer against the documents or tool results it came from. The check runs in code, without a second model.
- **Personal data.** [Remove contact details or restore them in one case](docs/data-masking.md). Both examples work with the core package alone and run without a key.
- **Runtime.** Providers use HTTP directly. Generated tools can run under Native AOT. The library also handles batches, compaction, token counting, voice, speech and images.

[Routing](docs/configuration.md) · [Tools](docs/tools.md) · [Costs](docs/budgets.md) · [Experimental APIs](docs/experimental-apis.md)

## Packages

The libraries target .NET 10 and .NET 11. Install the core and the providers you use. Keep the same version across packages. NuGet can report incompatible versions as warning `NU1608`.

- **[Ziarno](https://www.nuget.org/packages/Ziarno/0.3.0)** handles tasks, routing, retries, costs, budgets, tools and structured extraction.
- **[Ziarno.OpenAI](https://www.nuget.org/packages/Ziarno.OpenAI/0.3.0)** supports OpenAI, Azure OpenAI, compatible chat endpoints and Azure Speech.
- **[Ziarno.Anthropic](https://www.nuget.org/packages/Ziarno.Anthropic/0.3.0)** supports Anthropic Messages.
- **[Ziarno.Google](https://www.nuget.org/packages/Ziarno.Google/0.3.0)** supports Gemini on Vertex AI and through the Gemini API.
- **[Ziarno.Ollama](https://www.nuget.org/packages/Ziarno.Ollama/0.3.0)** supports local Ollama models, whisper.cpp and Piper.
- **[Ziarno.Generators](https://www.nuget.org/packages/Ziarno.Generators/0.3.0)** generates tools from `[ZiarnoTool]` methods.
- **[Ziarno.Usage.PostgreSql](https://www.nuget.org/packages/Ziarno.Usage.PostgreSql/0.3.0)** keeps usage records and [budgets shared by several instances](docs/databases.md#postgresql).
- **[Ziarno.Usage.Sqlite](https://www.nuget.org/packages/Ziarno.Usage.Sqlite/0.3.0)** keeps both [in a file on one machine](docs/databases.md#sqlite). It is experimental.

The seven runtime packages include [debugging support through NuGet symbols and Source Link](docs/testing.md#debug-a-released-package). The generator runs at compile time.

[Core](src/Ziarno/) · [OpenAI](src/Ziarno.OpenAI/) · [Anthropic](src/Ziarno.Anthropic/) · [Google](src/Ziarno.Google/) · [Ollama](src/Ziarno.Ollama/) · [Generator](src/Ziarno.Generators/) · [PostgreSQL](src/Ziarno.Usage.PostgreSql/) · [SQLite](src/Ziarno.Usage.Sqlite/)

For the two-provider example above, run these commands inside your application project.

1. `dotnet add package Ziarno --version 0.3.0`
2. `dotnet add package Ziarno.OpenAI --version 0.3.0`
3. `dotnet add package Ziarno.Anthropic --version 0.3.0`

## Try it

The budget example works without a provider. The two samples below require the .NET 11 SDK, the .NET 10 runtime and a configured provider. Live model calls can incur charges.

- **Quickstart** shows a plain answer, streaming, a typed result and a local-only task. From the repository root, run `cd samples/Quickstart`. Set the key using `dotnet user-secrets set "Ziarno:Providers:openai:ApiKey" "<key>"`, then use `dotnet run`.
- **SafeTools** demonstrates how a support desk handles tool calls after reading an email. It also builds as a native executable. The tool guide covers write modes and the source generator.

[Run Quickstart](samples/Quickstart/README.md) · [Run SafeTools](samples/SafeTools/README.md) · [Tool guide](docs/tools.md)

## Documentation

[Getting started](docs/getting-started.md) · [Upgrading](docs/upgrading.md) · [Checking answers](docs/verification.md) · [Masking personal data](docs/data-masking.md) · [Configuration](docs/configuration.md) · [Providers](docs/providers.md) · [Testing](docs/testing.md)

[Tools](docs/tools.md) · [Costs and budgets](docs/budgets.md) · [Databases](docs/databases.md) · [Architecture](docs/architecture.md) · [Experimental APIs](docs/experimental-apis.md)

## Do you need it?

If your application talks to one model from one place, use the provider's own client or Microsoft.Extensions.AI directly. Ziarno starts to pay off when you have several AI features, more than one provider, users whose spending has to be limited, or tools that change data.

## Status

*Ziarno* is Polish for *grain*. Say “ZHAR-no”.

Ziarno grew out of the author’s own applications. The private library has been in production since November 2026. Until 1.0, a minor release can introduce breaking changes. Review the changelog before upgrading.

[Changelog](CHANGELOG.md) · [Roadmap](ROADMAP.md) · [Contributing](CONTRIBUTING.md) · [Report a security issue privately](SECURITY.md)

## License

[Apache License 2.0](LICENSE)

Copyright 2026 Damian Tarnowski.

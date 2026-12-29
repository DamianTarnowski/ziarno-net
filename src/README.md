# Ziarno

A layer between a .NET application and language models, built on Microsoft.Extensions.AI. Your code asks for a task. Configuration decides which model answers, what happens when it fails and how much it may cost.

Install the core package and the providers you need at the same version. The example uses `Ziarno` and `Ziarno.OpenAI`. [Build the complete web service](https://github.com/DamianTarnowski/ziarno-net/blob/main/docs/getting-started.md) or [try a budget offline](https://github.com/DamianTarnowski/ziarno-net/tree/main/samples/Budget).

```csharp
builder.Services.AddZiarno(builder.Configuration).AddOpenAI();

// with IZiarno ai from dependency injection
var answer = await ai.Chat("assistant").GetResponseAsync("Why do bakers let dough rest?");
```

```json
{
  "Ziarno": {
    "UseKnownPricing": true,
    "Providers": { "openai": { "Type": "OpenAI" } },
    "Models": { "small": { "Provider": "openai", "Model": "gpt-6-luna" } },
    "Tasks": { "assistant": { "Model": "small" } }
  }
}
```

Set the key as `Ziarno:Providers:openai:ApiKey` in user secrets or `Ziarno__Providers__openai__ApiKey` in the environment.

- Retries, and failover to the next model when a provider is down
- Usage and cost estimates where pricing is known, with budgets per tenant and user
- Tools with write modes, marking of untrusted data and protection against incomplete calls
- Typed answers and data extraction with checks in code
- [Local masking and reversible pseudonymization](https://github.com/DamianTarnowski/ziarno-net/blob/main/docs/data-masking.md)
- Direct HTTP clients and generated tools for Native AOT

| Package | Contents |
|---|---|
| [Ziarno](https://www.nuget.org/packages/Ziarno) | Core |
| [Ziarno.OpenAI](https://www.nuget.org/packages/Ziarno.OpenAI) | OpenAI, Azure OpenAI, OpenAI-compatible servers, Azure Speech |
| [Ziarno.Anthropic](https://www.nuget.org/packages/Ziarno.Anthropic) | Claude |
| [Ziarno.Google](https://www.nuget.org/packages/Ziarno.Google) | Gemini on Vertex AI and through the Gemini API |
| [Ziarno.Ollama](https://www.nuget.org/packages/Ziarno.Ollama) | Ollama, whisper.cpp, Piper |
| [Ziarno.Usage.PostgreSql](https://github.com/DamianTarnowski/ziarno-net/blob/main/docs/databases.md#postgresql) | Usage records and budgets shared by several instances |
| [Ziarno.Usage.Sqlite](https://github.com/DamianTarnowski/ziarno-net/blob/main/docs/databases.md#sqlite) | Usage records and budgets in a file |
| [Ziarno.Generators](https://www.nuget.org/packages/Ziarno.Generators) | Source generator for `[ZiarnoTool]` methods |

Before 1.0, a minor release can introduce breaking changes. Check the [changelog](https://github.com/DamianTarnowski/ziarno-net/blob/main/CHANGELOG.md) and [experimental API policy](https://github.com/DamianTarnowski/ziarno-net/blob/main/docs/experimental-apis.md) before upgrading.

[Documentation, samples and source](https://github.com/DamianTarnowski/ziarno-net)

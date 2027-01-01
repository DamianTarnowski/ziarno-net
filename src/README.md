# Ziarno

**Check an AI answer without an API key.** On .NET 10 or 11, install the core with `dotnet add package Ziarno --version 1.0.0`. Pass the answer and its source texts to `AnswerVerifier.Verify` in `Ziarno.Verification`. The `Ziarno` package alone can flag a deadline of 7 days when the contract says 14. It checks values and quotations locally. Swapping two amounts that both appear in a document can go undetected.

[Run the single-file example](https://github.com/DamianTarnowski/ziarno-net/tree/v1.0.0#check-an-answer-without-a-key) · [Read the results and limits](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/verification.md)

## Connect a model

Ziarno also routes named tasks through Microsoft.Extensions.AI. Configuration selects the model and fallback order.

Use the same version of the core and all provider packages. The example uses `Ziarno` and `Ziarno.OpenAI`. [Build the complete web service](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/getting-started.md) or [try a budget offline](https://github.com/DamianTarnowski/ziarno-net/tree/v1.0.0/samples/Budget).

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

`UseKnownPricing` enables estimates. Chat calls without a price can go through without a budget reservation. Check `UsageScope.UnpricedCalls` and [configure pricing and budget rules](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/budgets.md) for all paid models.

- Retries and failover to the next model when a provider is down
- Usage and cost estimates where pricing is known, with budgets per tenant and user
- Tools with write modes, marking of untrusted data and protection against incomplete calls
- Typed answers and data extraction with checks in code
- [Local masking and reversible pseudonymization](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/data-masking.md)
- Direct HTTP clients and generated tools for Native AOT

| Package | Contents |
|---|---|
| [Ziarno](https://www.nuget.org/packages/Ziarno) | Answer verification, routing, budgets and tools |
| [Ziarno.OpenAI](https://www.nuget.org/packages/Ziarno.OpenAI) | OpenAI, Azure OpenAI, OpenAI-compatible servers, Azure Speech |
| [Ziarno.Anthropic](https://www.nuget.org/packages/Ziarno.Anthropic) | Claude |
| [Ziarno.Google](https://www.nuget.org/packages/Ziarno.Google) | Gemini on Vertex AI and through the Gemini API |
| [Ziarno.Ollama](https://www.nuget.org/packages/Ziarno.Ollama) | Ollama, whisper.cpp, Piper |
| [Ziarno.Usage.PostgreSql](https://www.nuget.org/packages/Ziarno.Usage.PostgreSql/1.0.0) | Usage records and budgets shared by several instances |
| [Ziarno.Usage.Sqlite](https://www.nuget.org/packages/Ziarno.Usage.Sqlite/1.0.0) | Usage records and budgets in a file |
| [Ziarno.Generators](https://www.nuget.org/packages/Ziarno.Generators) | Source generator for `[ZiarnoTool]` methods |

[Database setup](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/databases.md)

## Optional document example

[Try an order confirmation](https://github.com/DamianTarnowski/ziarno-net/tree/v1.0.0/samples/DocumentCheck). Kadr prepares the logo, Druk writes the PDF, Skan reads its text and Ziarno checks the deadline and total. Those preview dependencies stay in the example.

See the [1.x compatibility policy](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/compatibility.md). Check the [changelog](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/CHANGELOG.md) and [experimental API policy](https://github.com/DamianTarnowski/ziarno-net/blob/v1.0.0/docs/experimental-apis.md) before upgrading.

[Documentation, samples and source](https://github.com/DamianTarnowski/ziarno-net)

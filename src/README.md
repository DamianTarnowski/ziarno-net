# Ziarno

A layer between a .NET application and language models, built on Microsoft.Extensions.AI. Your code asks for a task. Configuration decides which model answers, what happens when it fails and how much it may cost.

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
- The cost of every call, and budgets per tenant and user
- Tools with write modes, marking of untrusted data and protection against incomplete calls
- Typed answers and data extraction with checks in code
- No vendor SDKs, works with Native AOT

| Package | Contents |
|---|---|
| `Ziarno` | Core |
| `Ziarno.OpenAI` | OpenAI, Azure OpenAI, OpenAI-compatible servers, Azure Speech |
| `Ziarno.Anthropic` | Claude |
| `Ziarno.Google` | Gemini on Vertex AI and through the Gemini API |
| `Ziarno.Ollama` | Ollama, whisper.cpp, Piper |
| `Ziarno.Generators` | Source generator for `[ZiarnoTool]` methods |

Version 0.x: a minor version may contain breaking changes, all of them listed in the changelog. Some areas are marked as experimental.

Documentation, samples and source: https://github.com/DamianTarnowski/ziarno-net

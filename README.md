# Ziarno

A .NET library that puts one predictable layer between your application and language models.

Your code asks for a task, such as `assistant` or `read-invoice`. Configuration decides which model answers, what happens when it fails, how much it may cost and which data it may see. The interfaces are the ones from [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai), so `IChatClient` stays `IChatClient`.

```csharp
builder.Services.AddZiarno(builder.Configuration).AddOpenAI().AddAnthropic();

// later, with IZiarno ai from dependency injection
var answer = await ai.Chat("assistant").GetResponseAsync("Why do bakers let dough rest?");
Console.WriteLine($"{answer.Text} ({answer.GetModelAlias()}, {answer.GetCost():0.000000} USD)");
```

```json
{
  "Ziarno": {
    "UseKnownPricing": true,
    "Providers": {
      "openai": { "Type": "OpenAI" },
      "anthropic": { "Type": "Anthropic" }
    },
    "Models": {
      "gpt": { "Provider": "openai", "Model": "gpt-6-luna", "Reasoning": "low" },
      "claude": { "Provider": "anthropic", "Model": "claude-haiku-5-5" }
    },
    "Tasks": {
      "assistant": { "Model": "gpt", "Fallback": [ "claude" ] }
    }
  }
}
```

*Ziarno* is Polish for *grain*. Say "ZHAR-no".

## What it does

**Tasks instead of model names.** Swapping a model, adding a fallback or changing the reasoning level is a configuration change. The configuration is checked when the application starts, so a model that is not defined or a missing key shows up then and not with the first customer. `CheckAsync` asks every task a short question, which also finds a wrong key or a model that the provider does not have.

**Failures handled once.** Retries respect `Retry-After`. When a provider is down, out of quota or rejects the key, the next model from the list answers. A model that keeps failing is skipped for a while.

**Costs you can see and limit.** Ziarno calculates the cost of every call to a model with a known price, including tool rounds and embeddings. A budget per tenant and per user is checked before the request is sent. The built-in one counts in memory; for several instances you connect your own store.

**Tools that are safe to give to a model.**
- Text that a tool in a `Toolbox` returns reaches the model marked as data, not as instructions, unless you declare the tool as trusted.
- A writing tool can run directly, wait for the user's approval or be left out, and you decide this per request.
- After a turn has read untrusted data, writes can be held by code, whatever the model was talked into.
- When the provider reports that the answer was cut off, a tool call from it never runs with half of its arguments.

**No vendor SDKs, ready for Native AOT.** The providers speak HTTP directly. Tools written with the source generator need no reflection at run time.

It also covers batches, conversation compaction, token counting, realtime voice, speech and images. Some areas are still marked as [experimental](docs/experimental-apis.md).

## Packages

| Package | What it contains |
|---|---|
| `Ziarno` | Tasks, routing, retries, failover, costs, budgets, tools, structured extraction |
| `Ziarno.OpenAI` | OpenAI and Azure OpenAI (Responses API), servers with an OpenAI-compatible `chat/completions` endpoint, Azure Speech |
| `Ziarno.Anthropic` | Claude (Messages API) |
| `Ziarno.Google` | Gemini on Vertex AI and through the Gemini API |
| `Ziarno.Ollama` | Local models in Ollama, whisper.cpp and Piper |
| `Ziarno.Generators` | Source generator for `[ZiarnoTool]` methods |

The libraries target .NET 10 and .NET 11.

Install the core and the providers you use. The example above needs:

```sh
dotnet add package Ziarno
dotnet add package Ziarno.OpenAI
dotnet add package Ziarno.Anthropic
```

Use the same version of all Ziarno packages. NuGet reports a mix, sometimes only as the warning NU1608.

## Try it

You need the .NET 11 SDK, the .NET 10 runtime and one API key.

```sh
git clone https://github.com/DamianTarnowski/ziarno-net
cd ziarno-net
dotnet user-secrets set "Ziarno:Providers:openai:ApiKey" "<key>" --project samples/Quickstart
dotnet run --project samples/Quickstart
```

[`samples/Quickstart`](samples/Quickstart/Program.cs) shows a plain answer, streaming, a typed result and a task that accepts only local models. [`samples/SafeTools`](samples/SafeTools/Program.cs) lets a model read an e-mail that tries to make it close every support ticket, and shows how writes are held and approved. It also compiles to a native executable.

## Documentation

- [Getting started](docs/getting-started.md)
- [Configuration](docs/configuration.md): tasks, models, retries, failover, data residency
- [Providers](docs/providers.md)
- [Tools](docs/tools.md): write modes, untrusted data, the source generator
- [Costs and budgets](docs/budgets.md)
- [Architecture](docs/architecture.md): why it is built this way
- [Experimental APIs](docs/experimental-apis.md)
- [Testing](docs/testing.md): how the library is tested, also against real models

## Do you need it?

If your application talks to one model from one place, use the provider's own client or Microsoft.Extensions.AI directly. Ziarno starts to pay off when you have several AI features, more than one provider, users whose spending has to be limited, or tools that change data.

## Status

Version 0.x. Ziarno began as a private library for the author's own applications, where it has been in production since November 2026. That is a short time, so expect rough edges. The public version is a cleaned-up part of it. Until 1.0 a minor version may contain breaking changes, and each one is listed in the [changelog](CHANGELOG.md). What comes next is in the [roadmap](ROADMAP.md).

Bug reports and ideas are welcome. Please read [CONTRIBUTING](CONTRIBUTING.md) first, and report security problems [privately](SECURITY.md).

## License

[Apache License 2.0](LICENSE). Copyright 2026 Damian Tarnowski.

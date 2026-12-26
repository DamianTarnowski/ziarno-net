# Route a request and read an invoice

[Source](Program.cs) · [Settings](appsettings.json) · [Build a web service with the NuGet packages](../../docs/getting-started.md)

This project references the source tree. Use the .NET 11 SDK and .NET 10 runtime. The first three steps call cloud models and can incur charges. For a first run with no providers, try the [budget example](../Budget/README.md).

## Run

From the repository root, enter `samples/Quickstart`. Set the key of one provider in development user secrets. For example, for OpenAI run the following commands with your own value for `<key>`.

```sh
dotnet user-secrets set "Ziarno:Providers:openai:ApiKey" "<key>"
dotnet run
```

The other supported settings are `Ziarno:Providers:anthropic:ApiKey` and `Ziarno:Providers:gemini:ApiKey`. This sample shares the `ziarno-dev` secrets profile with live tests. The sample disables `FailOnMissingCredentials` so unconfigured providers can be skipped. Read the model status lines first.

## Follow the output

1. The `assistant` task answers a short question. Look for the model alias and estimated cost.
2. The same task streams its answer.
3. The `read-invoice` task maps a synthetic invoice to a record. Check the date, currency and total against the [input](Program.cs).
4. The sensitive `private-notes` task tries a local Ollama model at `localhost:11434`. Without it the program reports that no local model answered. This task has no cloud fallback.

The last line totals calls and tokens. A cost can be unknown. See [pricing and usage](../../docs/budgets.md) before treating a total as complete.

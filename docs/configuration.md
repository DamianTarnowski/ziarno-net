# Configuration

Everything lives in the `Ziarno` section. `AddZiarno(builder.Configuration)` reads it, and `AddZiarno(options => …)` does the same in code. The configuration is validated when the application starts. An unknown model, a task without a model or a missing key stops the start with a message that names the setting. This works in applications that use the .NET host; without a host, the check runs when `IZiarno` is first resolved.

A misspelled *name of a setting* does not stop the start, because .NET configuration ignores keys it does not know. For providers, models, tasks and embeddings Ziarno logs a warning, for example about `Fallbacks` instead of `Fallback`. In code, or in other sections, nothing warns you, so look at the log after a change and check `Sensitive` and `Residency` carefully. `ai.Compliance` shows the mode and the violations that were found.

```json
{
  "Ziarno": {
    "FailOnMissingCredentials": true,
    "UseKnownPricing": true,
    "Providers": {
      "openai": { "Type": "OpenAI" },
      "vertex": { "Type": "Vertex", "Settings": { "ProjectId": "my-project", "Location": "eu" } },
      "local": { "Type": "Ollama", "Endpoint": "http://localhost:11434" }
    },
    "Models": {
      "gpt": { "Provider": "openai", "Model": "gpt-6-luna", "Reasoning": "low" },
      "flash": { "Provider": "vertex", "Model": "gemini-3.5-flash-lite", "Residency": "eu" },
      "gemma": { "Provider": "local", "Model": "gemma4:e4b", "Local": true }
    },
    "Tasks": {
      "assistant": { "Model": "gpt", "Fallback": [ "flash" ], "MaxOutputTokens": 2000 },
      "summarize-contract": { "Model": "flash", "Residency": "eu", "TimeoutSeconds": 120 },
      "patient-notes": { "Model": "gemma", "Sensitive": true }
    },
    "Embeddings": {
      "default": { "Provider": "openai", "Model": "text-embedding-3-large", "Dimensions": 1536 }
    }
  }
}
```

Keep keys out of this file. Use user secrets in development and environment variables or a secret store elsewhere, for example `Ziarno__Providers__openai__ApiKey`.

For a local startup check you can disable just the missing-credential check [for one run](getting-started.md#check-startup-without-a-key). Leave it enabled in deployments where every configured provider must be available. The [Quickstart sample](../samples/Quickstart/README.md) disables it because its provider list is deliberately optional.

## Tasks

| Setting | Meaning |
|---|---|
| `Model`, `Fallback` | The first model and the ones to try after it, in order |
| `Instructions` | System instructions added to every call of the task |
| `Reasoning` | Reasoning level, for example `none`, `low`, `medium`, `high` |
| `MaxOutputTokens`, `Temperature` | Defaults; a call can override them through `ChatOptions` |
| `TimeoutSeconds` | Limit for one attempt without streaming |
| `HedgeAfterSeconds` | If the model is still silent after this time, also ask the next one and take the faster answer. You may pay for both |
| `MaxToolRounds`, `MaxToolCalls`, `MaxWriteCalls` | Limits of one turn with tools |
| `ToolErrors` | `Model` lets the model correct a wrong tool call, `Fail` ends the turn with `ToolCallException` |
| `Sensitive` | Only models with `Local: true` may be used. Tasks for images, video, speech and voice have it too |
| `Residency` | Required data region, for example `eu`. Also in tasks for images, video, speech and voice |
| `PromptCacheTtl` | How long the provider keeps the cached beginning of a prompt, for example `1h`. `off` sends no automatic cache marks (Claude, GPT-6, Gemini 4), which saves the price of writing a prompt you will not repeat |
| `Compaction` | Summarizes old parts of a long conversation |

A task called `default` is what you get from a plain `IChatClient` in dependency injection.

## Retries

Network errors, rate limits (429) and 5xx responses are retried on the same model with growing delays and with respect for `Retry-After`. How many times depends on whether another model can take over.

| Situation in chat | Retries | Longest `Retry-After` it waits for |
|---|---|---|
| No healthy fallback is waiting | `Retry:MaxRetries` (3) | `Retry:MaxRetryAfterSeconds` (60) |
| A healthy fallback is waiting | `Retry:RetriesWithFallback` (1) | `Retry:MaxRetryAfterSecondsWithFallback` (5) |
| The task sets its own `MaxRetries` | That number, with or without a fallback | `Retry:MaxRetryAfterSeconds` (60) |

A fallback counts as healthy when it has credentials and is not being skipped after errors of its own. When the wait would be longer than the limit, Ziarno does not wait: the next model answers, or your code gets the error if there is none. Speech, images and video always use `Retry:MaxRetries`, because another model there means another voice or style. An exhausted quota is not retried, although providers also report it with status 429.

In a streamed answer, retries and failover work until the first part of the answer arrives. After that an error reaches your code, because the user has already seen some text.

A timeout is not retried when the task has a fallback, because a silent provider would otherwise cost several timeouts in a row. Change this with `Retry:TimeoutRetriesWithFallback`.

To get the behavior from before 1.0.0, set `Retry:RetriesWithFallback` to 3 and `Retry:MaxRetryAfterSecondsWithFallback` to 60.

## Failover

The next model answers when the previous one is unavailable, returns a server error, times out, is rate limited, has run out of quota or rejects the credentials. The same happens when the budget does not allow the call, because a cheaper model may still fit.

Failover does not happen for an invalid request, a context that is too long or an answer cut off by the output limit. Another model would most likely fail in the same way, and you would pay twice to learn it. A content filter block switches models only with `Failover:OnContentFilter`. That covers a request the provider rejected and an answer it stopped before any text, for example Gemini `SAFETY` or a refusal by Claude. The blocked attempt has its own usage record (`abandoned`), because providers usually charge for it.

After three failures in a row (`Failover:BreakAfterFailures`) a model moves to the end of the list for 60 seconds, and for longer if it keeps failing. An exhausted quota or a rejected key does this at once and for 15 minutes; a daily quota does it until the quota resets. `ai.ModelStatuses()` shows the current state.

## Data residency and sensitive tasks

`Residency` on a model is your statement about where the model processes data, and `Residency` on a task is a requirement. If they do not match, the application does not start. In development (`Development`, `Test`, `Testing`, `Local`) a residency mismatch is only a warning, so that you can work with other models.

`Sensitive: true` allows only models marked `Local: true`, and a violation stops the start in every environment. The only exception is `Compliance:RelaxSensitive`, which works in relaxed mode and is meant for tests with invented data.

`Ziarno:Compliance` changes the mode (`Auto`, `Strict`, `Relaxed`) and sets a residency for the whole application, including embeddings, speech, images and voice. A task can replace it with its own `Residency`, and `any` removes the requirement for that task. Ziarno checks what you declared. It cannot check where a provider really runs a model.

## Console programs

In a new console project, add the `Microsoft.Extensions.Hosting` package and import `Microsoft.Extensions.Hosting` for `Host` and `HostApplicationBuilderSettings`. Import `Microsoft.Extensions.DependencyInjection` for the registration methods. Calling `AddOpenAI` also requires the `Ziarno.OpenAI` package.

The working directory can differ from the project folder. To find `appsettings.json` when you start the process elsewhere, copy it to the output directory and set the content root as shown below.

```csharp
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
```

```xml
<ItemGroup>
  <Content Include="appsettings*.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

By default, the host loads user secrets in the `Development` environment when the project has a user secrets ID. The [Quickstart](../samples/Quickstart/Program.cs) calls `AddUserSecrets` explicitly and can load them in other environments too.

To check startup without a key, set `Ziarno:FailOnMissingCredentials` to `false` and inspect `ai.ModelStatuses()`. A model missing its provider key reports `NotConfigured`. Checking the status makes no model request. When Ziarno finds no providers, models or tasks at all, it logs a warning at startup.

## Model changes

At startup Ziarno logs a warning when a configured model has been shut down or will be within 90 days, and when your own `Pricing` still has the price from before an announced change. The dates come from a list inside the package, so an old package knows less.

`RetiredModels` replaces an old name everywhere and logs a warning:

```json
{ "Ziarno": { "RetiredModels": { "gemini-3.6-flash": "gemini-3.8-flash" } } }
```

## Language

Ziarno writes a few texts of its own for the model, for example the note about untrusted data or the message about a held write. They are in English. Set `Ziarno:Language` to `Polish` if your prompts are Polish. The setting applies to the whole process from the moment Ziarno creates its client. If your startup code reads such a text itself, for example `UntrustedData.Instructions`, set `ZiarnoTexts.Language` before that.

`PolishStyle`, `PolishNames`, `PolishPlural` and `PolishIds` in the namespace `Ziarno.Polish` help applications with Polish users. Their texts are Polish on purpose.

## Observability

Traces and metrics follow the OpenTelemetry conventions for generative AI. They contain model names, durations and token counts. Costs are in the [usage records](budgets.md).

Prompts and answers are not included, unless you set the standard variable `OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT` to `true`, which Microsoft.Extensions.AI respects. Tasks with `Sensitive: true` ignore that variable.

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(ZiarnoTelemetry.SourceName))
    .WithMetrics(metrics => metrics.AddMeter(ZiarnoTelemetry.MeterName));
```

During an outage most of the log comes from `HttpClient`, which writes four lines for every attempt. Ziarno itself reports each retry and each switch to another model as a warning. To keep only those:

```json
{
  "Logging": {
    "LogLevel": {
      "System.Net.Http.HttpClient": "Warning"
    }
  }
}
```

`Ziarno:Telemetry` set to `false` turns off the spans of chat and embedding calls. Tool calls, moderation, token counting and Vertex ranking keep their own short spans, which cost nothing when nobody listens to the source.

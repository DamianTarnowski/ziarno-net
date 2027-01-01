# Write a chat provider

Suppose your reporting service can send chat requests only to one approved gateway. The gateway already speaks Chat Completions. A small provider can check the address and require a key while reusing the existing HTTP client.

If you only need a different base URL, configure [OpenAICompatible](providers.md#openai-compatible-servers) directly. Write a provider when you need your own validation rules or a different client.

## Run the offline example

From a checkout with the .NET 11 SDK, run the [CustomProvider sample](../samples/CustomProvider/Program.cs).

```sh
dotnet run --project samples/CustomProvider
```

The sample builds a real gateway client and sends no HTTP requests. It reads no credentials. Each check has a fresh service container and its own client counter. The program exits with an error if any check fails.

| Configuration | Expected outcome |
|---|---|
| Approved endpoint and a nonempty placeholder key | Two calls to `Chat("summarize")` create one gateway client in total. |
| Different endpoint, missing credentials allowed | Resolving `IZiarno` fails validation for `Endpoint`. |
| Override `Settings:RequireApiKey` to `false` | Resolving `IZiarno` fails validation for `Settings`. |
| Missing key, default policy | Resolving `IZiarno` fails validation for `ApiKey`. |
| Missing key, `FailOnMissingCredentials` set to `false` | The model is `NotConfigured`. A call to the task fails locally without creating a gateway client. |

The [sample project](../samples/CustomProvider/CustomProvider.csproj) uses the stable chat provider contract in Ziarno 1.0. In your own project use the same release of `Ziarno` and `Ziarno.OpenAI`. Only the client factory in this example needs the latter.

## Follow one task

[GatewayProvider](../samples/CustomProvider/GatewayProvider.cs) implements `Ziarno.Providers.IZiarnoProvider`. Its `Types` collection contains the string `ReportsGateway`. Choose a unique type name. Ziarno compares names without regard to case.

In [Program.cs](../samples/CustomProvider/Program.cs), `AddZiarno(…).AddProvider<GatewayProvider>()` registers the provider as a singleton. The configuration connects four names.

| Name | Meaning |
|---|---|
| `summarize` | Task requested by application code through `ai.Chat("summarize")` |
| `writer` | Model alias used in the task and in `ai.ModelStatuses()` |
| `reports` | Provider entry selected by that alias, with `Type` set to `ReportsGateway` |
| `summary-v1` | Model ID sent to the client in `ChatOptions.ModelId` |

Change the sample's approved endpoint and model ID to match your service. For a hosted application, use [configuration](configuration.md) and supply the key through a secret store or `Ziarno__Providers__reports__ApiKey`. The sample's placeholder only exercises the presence check.

## Separate configuration from credentials

`Validate` checks the structure of each referenced provider entry. The example accepts exactly one HTTPS base address and rejects provider settings overrides. Return errors that name the setting. Keep keys, request content and untrusted values out of the messages.

`ValidateCredentials` reports a missing key separately. With the default policy, a .NET host fails startup. In the sample, a plain service container runs validation when it first resolves `IZiarno`. When missing credentials are allowed, Ziarno skips the affected models and can use configured fallbacks.

The sample calls `GetResponseAsync` only on the disabled task. It has no fallback. Ziarno raises an `LlmException` with kind `Unauthorized`, code `missing_credentials` and no HTTP status. That tells you a key was missing at startup. The gateway never saw the request.

## Supply a client factory

Register [GatewayClientFactory](../samples/CustomProvider/GatewayClientFactory.cs) with `services.AddSingleton<GatewayClientFactory>()`. The container injects it into the provider. The factory calls `OpenAICompatibleProvider.CreateChatClient` to build a standard Microsoft.Extensions.AI `IChatClient`. To use another Microsoft.Extensions.AI client, replace the factory and adapt the validation rules. The provider has to support only the operations it advertises.

- Create a fresh client for each factory call. Ziarno caches it by provider and timeout settings, shares it across concurrent calls and disposes it with the container. Returning a singleton owned by the container gives the same client two owners.
- Read the effective settings from `context.Options`. A task can override the timeout. For a custom HTTP transport, use `IHttpClientFactory` from `context.Services` with `context.HttpClientName`.
- Avoid resolving `IChatClient` from the same container inside the factory. Ziarno registers task clients there, so that lookup can start building the same pipeline again.

Under the standard budget policy, chat calls without a price can proceed without a reservation. Configure prices for paid routes and check `UsageScope.UnpricedCalls`. If a payer and price are required, see [RequireSubject and RequirePricing](budgets.md) before enabling the task.

## If you implement the protocol

The client handles requests, responses and streaming. Ziarno selects the model and applies the task's retries, fallbacks and usage accounting. A second retry loop inside the client can multiply attempts.

- Honor the cancellation token. If a stream ends before the protocol signals completion, report an error. A normal end tells the caller the answer is complete.
- Throw `LlmException` for provider-specific failures. Use `LlmErrorKind.RateLimited` and set `RetryAfter` when the service gives a delay. Ziarno also translates common HTTP, connection, timeout and JSON exceptions for external chat providers.
- Return token counts in `ChatResponse.Usage` and emit `UsageContent` when streaming. The pipeline uses these counts for usage records and budgets.

Configure [prices for your model](budgets.md). With prices but no token counts, Ziarno can estimate the charge from text length. Without a price or a provider charge the cost is unknown. A zero total in a report can hide unpriced calls.

The offline checks cover registration, reuse, validation and the local error path. Test actual responses, fallback, cancellation, truncated streams and usage separately against your service. See the [testing guide](testing.md).

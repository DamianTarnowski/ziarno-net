# Providers

To register a gateway with its own validation rules, see [Write a chat provider](writing-a-provider.md).

A provider is an entry in `Ziarno:Providers` with a `Type`. You can have several providers of the same type, for example two Azure resources.

| Package and registration | `Type` | Required settings |
|---|---|---|
| `Ziarno.OpenAI`, `.AddOpenAI()` | `OpenAI` | `ApiKey` |
| | `AzureOpenAI` | `Endpoint`, and `ApiKey` or a [managed identity](#openai-and-azure-openai) |
| | `OpenAICompatible` | `Endpoint`, usually `ApiKey` |
| | `AzureSpeech` | `Endpoint` or `Settings:Region`, `ApiKey` |
| `Ziarno.Anthropic`, `.AddAnthropic()` | `Anthropic` | `ApiKey` |
| `Ziarno.Google`, `.AddGoogle()` | `Vertex` | A Google credentials file; `Settings:ProjectId` when the file has no quota project |
| | `GeminiApi` | `ApiKey` |
| `Ziarno.Ollama`, `.AddOllama()` | `Ollama` | none; `Endpoint` defaults to `http://localhost:11434` |
| | `WhisperCpp`, `Piper` | `Endpoint` |

An `Endpoint` has to be complete. For `OpenAI` and `OpenAICompatible` it usually ends with `/v1`, because Ziarno adds only the last part, such as `/responses`. A wrong address and a wrong model name both come back as 404.

All of them are plain HTTP clients. They do not follow redirects. The `Settings` of each type are described in the XML documentation of the provider class (`OpenAIProvider`, `AnthropicProvider` and so on), so your editor shows them. The most useful ones are below.

## OpenAI and Azure OpenAI

Chat uses the Responses API. Responses are not stored at the provider (`Store` is false by default), and reasoning travels between tool rounds in encrypted form.

```json
{
  "openai": { "Type": "OpenAI" },
  "azure": { "Type": "AzureOpenAI", "Endpoint": "https://my-resource.openai.azure.com" }
}
```

To use the managed identity of Azure App Service instead of a key, set `Settings:TokenSource` to `Application` and register `builder.Services.AddAzureAppServiceOpenAITokens()` ([experimental](experimental-apis.md), `ZIARNO030`). It works only in App Service. Elsewhere, for example in a container or on a virtual machine, register your own `IAzureOpenAIAccessTokenSource`.

For Azure, `Model` is the name of the deployment. Ziarno recognizes GPT-6 by a name that starts with `gpt-6`, so keep the name of the model in the name of the deployment. For these models `Reasoning` is sent as the levels they accept (`none` and `minimal` become `low` for Sol and Astra), and `Temperature` and `TopP` are left out while the model reasons.

## OpenAI-compatible servers

`OpenAICompatible` talks to `POST {Endpoint}/chat/completions`: OpenRouter, vLLM, llama.cpp, LM Studio, Mistral, DeepSeek, Groq and others. It supports chat only.

```json
{
  "openrouter": { "Type": "OpenAICompatible", "Endpoint": "https://openrouter.ai/api/v1" },
  "vllm": { "Type": "OpenAICompatible", "Endpoint": "http://localhost:8000/v1", "Settings": { "RequireApiKey": "false" } }
}
```

Servers differ in what they accept. `StructuredOutput` chooses how a JSON schema is sent: `JsonSchema` lets the server enforce it, while `JsonObject` and `Instructions` only describe it to the model. `MaxTokensParameter` changes the name of the output limit.

For generated tool schemas, see [optional fields and strict mode](tools.md#optional-fields-and-strict-mode). Two streamed calls with distinct IDs can invoke the same parameterless function in one response, even if a compatible server omits the index.

## Anthropic

Prompt caching is on by default. Thinking blocks and their signatures are kept between tool rounds. Claude limits how complex the schemas of strict tools may be. If a request goes over the limit, Ziarno sends it again with fewer strict tools and remembers which set worked. The limits depend on the model; `Settings:MaxStrictTools`, `MaxStrictUnionParameters` and `MaxStrictOptionalParameters` replace the built-in ones.

When a Claude model refuses a request, Anthropic can let another model answer it. The attempt accounting below applies since 0.3.0. [Version 0.2.1](https://github.com/DamianTarnowski/ziarno-net/blob/v0.2.1/docs/providers.md#anthropic) counts only the returned message. Ziarno asks for this by default. To turn this off, set `Settings:RefusalFallback` to `false`. A refusal then ends the answer with `FinishReason` set to `ContentFilter`.

`ChatResponse.Usage` describes the returned message. When Anthropic reports a `fallback_message` in `usage.iterations`, the chat usage record and budget include the billed attempts. A refusal after some output is billable. A refusal before output depends on the [category in Anthropic’s billing rules](https://platform.claude.com/docs/en/build-with-claude/refusals-and-fallback/pricing). Ordinary search iterations are already in the answer’s usage. They are counted once.

Each attempt is priced separately. Ziarno checks the fallback model’s prices under the same provider and in the requested model’s currency. It uses the charge if all matching prices give the same amount for that attempt. If no price matches or the amounts differ, the estimate uses the requested model’s rate. Ziarno cannot infer omitted attempts. If the provider or gateway leaves out the [attempt breakdown](https://platform.claude.com/docs/en/build-with-claude/refusals-and-fallback/server-side-fallback/pricing), compare with the provider’s bill or disable server-side fallback.

A web search and an application tool can run in the same step. A pause during code execution also keeps the completed search and its continuation together in the conversation.

## Google

`Vertex` reads a credentials file: the one from `gcloud auth application-default login`, the path in `GOOGLE_APPLICATION_CREDENTIALS` or `Settings:CredentialsPath`. The file may belong to a user or to a service account. The metadata server of Cloud Run or GKE and workload identity federation are not supported directly; there, set `Settings:TokenSource` to `Application` and register your own `IGoogleAccessTokenSource`. `Settings:Location` can be `global`, a multi-region such as `eu`, or a single region.

`GeminiApi` uses a key from Google AI Studio. If you set your own `Endpoint`, for example of a proxy, voice needs the address of the live API in `Settings:LiveEndpoint` as well, and tokens for the browser need `Settings:AuthTokensEndpoint`.

With a `GeminiApi` key, the instructions and tools of a voice conversation can be changed only before the first question. Later the provider accepts new settings but keeps using the old ones, so Ziarno throws `NotSupportedException` and the conversation goes on unchanged. Vertex takes new settings at any time.

Two limits of speech: in a dialog read by a Gemini voice the language comes from the text, and `SpeechTurn.Language` has no effect. Video through the Gemini API is written from its documentation and has not been tested with a real call; Vertex has.

## Realtime voice

During a supported Gemini Live settings change, messages wait for the replacement connection. They keep their order and use the old connection if the change fails. A change can cancel an answer that is still in progress. A question with images is sent as a unit.

Closing the session stops delivery to the application. Ziarno records final usage it has already received, even when the application has not read it. If the user hangs up before usage arrives, the last answer may be missing from the [cost totals](budgets.md#limit-spending). Check `RealtimeSessionInfo.Turns` for the turn that reached the session limit.

Since 0.3.0, the payer and operation are captured at session start. A session opened without a payer stays that way even if another tenant closes it. `RealtimeSessionInfo.Cost` covers the session's `Currency`. Read `CostByCurrency` for a snapshot of totals that includes other transcription currencies.

## Ollama, whisper.cpp and Piper

Images for Ollama are passed as `DataContent`; an address of an image is refused, because Ollama does not download it. So are tools that run at the provider, such as `HostedWebSearchTool`. Fields that Ziarno does not know, for example `num_ctx`, can be sent with the standard `RawRepresentationFactory`:

```csharp
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

var options = new ChatOptions();
options.RawRepresentationFactory = _ => new JsonObject { ["options"] = new JsonObject { ["num_ctx"] = 32768 } };
```

The other chat providers accept a `JsonObject` with fields of their request in the same way. The fields `model` and `stream` cannot change the request: a value other than the one that Ziarno sends is refused with `InvalidRequest`. For Gemini they are always refused, because the model is in the address. To use another model, add it to the configuration and use it in a task or by its alias. For a stream, call `GetStreamingResponseAsync`.

Mark models that run on your own hardware with `"Local": true`. Only such models are allowed in tasks with `Sensitive: true`. For a server in a private network, `Settings:PrivateNetwork` set to `true` refuses connections that resolve to a public address. It also turns off redirects and proxies.

## Options that are not sent

Models and their APIs differ in which options of `ChatOptions` they accept. An option that would make the request fail or that the API does not have is left out. For OpenAI and Claude the log gets one warning per model.

| Option | Left out for |
|---|---|
| `Temperature`, `TopP` | Claude, Gemini 4, GPT-6 while it reasons |
| `TopK` | Claude, OpenAI and Gemini 4 |
| `Seed` | OpenAI and Claude |
| `FrequencyPenalty`, `PresencePenalty` | OpenAI, Claude and Gemini |
| `StopSequences` | OpenAI |

`OpenAICompatible` sends all of them, because servers differ. What the model really needs can be sent with `RawRepresentationFactory`.

## Dates in typed answers

OpenAI, Ollama and OpenAI-compatible servers in the `JsonSchema` mode force the answer to match your schema while the model is writing it. With a `DateOnly` field, a small model then sometimes returns a wrong year in a valid format, for example 3113 instead of 2026. No error is raised. Ziarno adds the expected format to the description of date and time fields for these providers. In our measurement with `gpt-6-luna` and invoices with the date written in words, 20 of 30 dates were correct without the description and 30 of 30 with it. The sample is small, so keep checking important dates in code.

## Your own provider

Implement `IZiarnoProvider` and register it with `AddProvider<T>()`. Its chat client is an ordinary `IChatClient`; the pipeline of Ziarno around it adds the retries, fallback models, costs and tools. The client can rely on a few things:

- `LlmException` with the right `Kind` gives you the most, because the kind decides about retries and fallback models. An `HttpRequestException`, a `JsonException` and a timeout are translated for you. Other exceptions are treated as errors in the code and go straight to the caller.
- `TimeoutSeconds` of the provider ends a call without streaming, and in a stream it limits each wait for the next update (600 seconds when you do not set it). It works also when the client does not look at its cancellation token.
- Set `FinishReason` on the last update of a stream. An answer that ends at the moment when its time runs out is kept only when the client has marked its end.
- Report `UsageDetails`, with cached tokens included in the input. Without it the cost of a model with a price is estimated from the length of the texts.
- State that the provider needs back in the next round belongs in `AdditionalProperties` of the message, as text.

Since 0.3.0 the provider kit has `ProviderUsageProgress.Request.UpdateBilledAttempts`. Supply a nonempty snapshot of billed attempts in order, including the serving model. Each call replaces the previous snapshot. Only the last attempt may be incomplete. Exclude unbilled refusals.

The helpers for HTTP, streaming and errors are public but [experimental](experimental-apis.md) (`ZIARNO006`), because their shape may still change.

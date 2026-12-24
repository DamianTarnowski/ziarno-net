# Changelog

Changes in behavior are listed even when no signature changed. Before 1.0 a minor version may contain breaking changes.

## 0.2.0 (2026-12-24)

First public version. The 0.1.x versions were private.

Packages: `Ziarno`, `Ziarno.OpenAI`, `Ziarno.Anthropic`, `Ziarno.Google`, `Ziarno.Ollama` and `Ziarno.Generators`, for .NET 10 and .NET 11.

A few things work differently than you may expect, so they are listed here:

- A tool call from an answer that was cut off by the output limit never runs. You get an `LlmException` with `OutputTruncated`. In an OpenAI voice session the model is told instead and can call the tool again.
- In a stream, tool calls arrive at its end, when the provider has confirmed that the answer is complete.
- A tool call with an unknown argument name and a missing declared one does not run, and neither does a call with blank or missing arguments for a tool that has parameters, when it comes from OpenAI or a compatible server. The model gets an error and can try again.
- With `ChatToolMode.None` no tool runs, also when the model calls one anyway. With `ChatToolMode.RequireSpecific`, calls of other functions are refused until the model has called the required one. A durable run stops forcing the call after that too, so the model can answer.
- Nobody is asked to approve a call that cannot run, for example one without a required argument. The model gets the reason instead.
- When Claude refuses partway through an answer and Anthropic lets another model finish it, the tool calls of the first model do not run. The cost of the part before the refusal is not counted ([details](docs/providers.md#anthropic)).
- Ollama refuses tools that run at the provider, such as `HostedWebSearchTool`, instead of leaving them out.
- With `UntrustedDataWritePolicy.HoldWrites`, untrusted data holds the writes of every `Toolbox` used in the turn, not only of the one that read it.
- The spending limits of a provider and an empty account are `QuotaExhausted`. They are not retried, and the next model from the list answers.
- `model` and `stream` in the object from `RawRepresentationFactory` cannot change the request. Another value than the one Ziarno sends is refused before sending; the configuration and the call decide about both.
- `Temperature` and `TopP` are left out for GPT-6 models that reason and for Gemini 4, because these models reject or ignore them.
- Where a provider enforces the schema of a typed answer, date and time fields get a description of the expected format ([why](docs/providers.md#dates-in-typed-answers)).
- Tools from the generator refuse ambiguous arguments. `05/12/2026` is not accepted as a date and `12,50` is not accepted as a number; the model gets an error and can try again.
- A number that is not a member of an enum, or that is too large for `float` or `double`, is refused at any depth of the arguments, also in tools from `AIFunctionFactory`.
- When a provider reports usage for a call that failed, was retried or was cancelled, that usage is recorded and charged to the budget.
- A budget counts in one currency. A voice conversation with a model priced in another one is refused before the connection is made, and so is one whose model and transcription are priced in different currencies.
- `GetCost()` is null when the cost of a call is not known. That includes a hedged call whose cancelled attempt is still closing; its record arrives later.
- An image answer from Gemini that did not end normally is an `LlmException`, also when it contains an image.
- Startup logs a warning when a configured model is retired or will be within 90 days.
- Tasks with `Sensitive: true` never write prompts to traces.
- When your own code throws, the log keeps the type, the code and the stack trace of the exception, but not its message.
- Texts that Ziarno writes for a model are in English, or in Polish with `Ziarno:Language` set to `Polish`.

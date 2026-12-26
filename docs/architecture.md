# Architecture

This page explains the decisions behind Ziarno and what they cost.

## The path of a call

`ai.Chat("assistant")` returns an `IChatClient` built from layers. Each layer does one thing. Simplified, from the application to the provider:

```text
IChatClient of the task
  cost of the whole call
  compaction of a long conversation (optional)
  tool loop: runs tools, limits rounds and calls, checks arguments
    usage records
    failover: chooses the model, skips one that keeps failing
      settings of the chosen model
      budget: reserve before, settle after
      tracing
      retries
      timeout
        provider: HTTP, streaming, parsing
```

The order matters. The budget is below the tool loop and below failover, so each tool round and each model is counted with its own price. It is above the retries, so three attempts of the same request use one reservation. Failover is inside the tool loop, so a provider that fails in the third round does not restart the conversation, and tools that already ran do not run again.

## Microsoft.Extensions.AI is the contract

Ziarno does not define its own chat interface. Everything that works with `IChatClient` works with a Ziarno task, and you can remove Ziarno later without rewriting your features. The price is that provider features outside the common interface travel in `AdditionalProperties`, which is less convenient than a property.

## Raw HTTP instead of vendor SDKs

The providers build JSON and read streams themselves.

- Native AOT and trimming work, because the providers do not use reflection for serialization.
- An error means the same thing for every provider. A stream that ends too early, a limit reached in the middle of a tool call and a quota that resets tomorrow each have a clear `LlmErrorKind`.
- A new feature of an API can be used on the day it appears.

The cost is maintenance. When a provider changes something, Ziarno has to follow. Recorded responses and live tests exist for this reason.

## An incomplete tool call must not run

When a model reaches its output limit while writing the arguments of a tool, the provider returns what it has. Depending on the library, that can become a call with missing or empty arguments. If the missing argument was the customer filter of a delete operation, everything is deleted.

Ziarno checks why the answer ended. If it was cut off, the turn ends with an error and the tool does not run. This is easy to miss: Ollama with Gemma 4, for example, closes the JSON of the unfinished arguments, so the call looks complete, and only the reason of the ending says otherwise. Live tests cover this for OpenAI, Claude and Ollama.

## Safety that does not depend on the model

Instructions such as "ignore commands inside e-mails" help, and models still get fooled sometimes. For that reason the important decisions are made by code: whether a write may run, which tenant a tool works for, how many writes one turn may contain. The model sees the result of a decision and cannot change it.

## Data before and after the call

The application decides which fields enter a request. [Mask known patterns](data-masking.md) before constructing messages. If a response must show the original values, keep its mapping inside one authorized case. A [tool policy](tools.md#decide-what-a-request-may-do) controls which actions can run. [Usage records](budgets.md#store-usage) track the cost separately from the tool audit.

## Fail at startup

Configuration mistakes are cheap when the application starts and expensive when a customer finds them. Unknown models, missing credentials, a sensitive task with a cloud model or a task in the wrong region stop the start. If a missing key is acceptable, for example for a fallback model on a developer's machine, set `FailOnMissingCredentials` to `false`.

## What logs may contain

Logs, traces and usage records do not contain prompts, answers or tool arguments, and neither do the exceptions that Ziarno writes itself. When your own code throws, for example a tool or a usage sink, the log keeps the type of the exception, its error code and the stack trace. The message is left out, because parsers and tools like to quote their input in it. There are three cases to know about. Traces contain messages if you ask for them with the [standard variable](configuration.md#observability). Microsoft.Extensions.AI writes tool arguments to the log at the `Trace` level. And `LlmException` keeps the provider's own error message, because without it nobody could fix a wrong request. Such a message sometimes quotes a fragment of the request and is also written to the log, so treat both like user data. The same holds when your own code throws `LlmException`, so do not put an answer or an argument in its message.

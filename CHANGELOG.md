# Changelog

Changes in behavior are listed even when no signature changed. Before 1.0 a minor version may contain breaking changes.

## 0.2.1 (2026-12-26)

When upgrading, move all installed packages to 0.2.1 together. Check your handling of overlapping contact details, expired reservations and draft rejection.

[Upgrade guide](docs/upgrading.md) · [NuGet](https://www.nuget.org/packages/Ziarno/0.2.1) · [Compare v0.2.0 and v0.2.1](https://github.com/DamianTarnowski/ziarno-net/compare/v0.2.0...v0.2.1)

### Masking and JSON

- `AiPseudonymizationSession` replaces overlapping dictionary entries, document numbers, other identifiers and email addresses in full. An exact dictionary value keeps its category. Overlaps that extend beyond each other share one `term` marker. Short names match whole words and common Polish endings, so `Ada` leaves `Adam` intact. Register forms with a changed stem separately.
- The case dictionary respects JSON field boundaries and decoded letters. A comma between array items is separate from the comma in a price. The protected cache distinguishes markers for numbers and strings.
- `Protect` finds escaped values in JSON and refuses hidden markers, more than eight levels of embedded JSON, and text that would exceed the size limit after substitution. A single `[` at the end of plain text is allowed. `RestoreText` preserves JSON quoting for names, paths and multiline values. A standalone marker still restores the original field value.
- Masked numeric identifiers stay valid in JSON and JSON Lines. In a protected document a bare number, boolean or null becomes a quoted marker. `RestoreText` restores its original type and spelling for whole values. A key, a quoted identifier or a marker inside a longer string stays text.
- A label such as `tel.` or `phone:` lets `PiiMasker` recognize nine digits without separators or a grouped number followed by a note (`tel. 601 234 567-office`). Both `PiiMasker` and `AiPseudonymizationSession` check the values of common phone fields in JSON, including `tel`, `phone`, `phoneNumber`, `telefon` and `fax`, and the direct entries of phone arrays. `RestoreText` preserves the distinction between a number and a string of digits.
- `PiiMasker` now covers quoted passwords, compound setting names, truncated private keys and card or phone numbers next to dates, address numbers or postal codes. A card marker leaves a following time, amount or phone number intact even when phone masking is off.
- `PiiMasker` recognizes adjacent grouped cards, a PESEL split after the date and grouped phones next to a label, a date or another number. It preserves a currency suffix on an amount and recognizes short uppercase suffixes on hyphenated codes labeled `SKU` or `Ref.`.
- A comma in CSV or a slash after a verified grouped identifier no longer hides it from the masker. A phone number can follow a `.pl` domain or precede a price, quantity, date or postal code. Text in the next column no longer hides a card number.
- An amount with a sign before a date or another amount, such as `+1500.00 24.12.2026`, is no longer masked as a phone number.

### Budgets and batches

- `InMemoryLlmBudget.Spent` releases expired durable reservations on every counter view, even when no new request arrives. A late receipt reports `SettledWithoutReservation` whether or not a counter was read first. It still charges the actual amount once. Ordinary calls in progress keep their estimates.
- A restored in-memory receipt now replaces the amount originally reserved. Exporting an ordinary call after settlement no longer reopens it. Closing the day retires its alert counters even if no new work has arrived.
- A pending reservation keeps its original limits, including unlimited counters, when restored. A local clock adjustment cannot release yesterday’s reservation against a newly opened daily counter with the same date. A new reservation with no estimate still holds the currency of that counter.
- The in-memory budget keeps the currency of a limit also for a call whose cost is not known yet, such as an open voice conversation. A call in another currency used to get in, and a part of the spending then did not count against the limit.
- A batch sent without a payer no longer charges whoever collects its results, also when that process has a `BudgetOptions.DefaultSubject` or an open `LlmBudget.For`. The cost is then in records without a tenant and outside the budget; with a budget in use, the log has a warning. Send batches inside `LlmBudget.For`, or set `DefaultSubject` in the process that sends them.
- [Budget sample](samples/Budget) compares two requests one minute apart using the in-memory counters and an adjustable clock. No provider is needed.

### Tool calls, drafts and durable runs

- `IRejectableToolDraftStore.RejectAsync` with an `approvalHash` rejects a draft only in the version that the user has seen, so a newer proposal of another session stays. `InMemoryToolDraftStore` does it in one step. The default implementation for other stores first loads the draft and then rejects it, so your own store should compare and reject in one conditional `UPDATE`.
- For OpenAI and compatible servers, a tool with a field that can only be left out (not required, without a default and without `null`) goes without strict mode also when the field is inside a nested object, a list or a `$ref`. Until now only the parameters themselves counted, so the model had to invent a value for the nested field. A property of a C# class counts as such a field unless it is nullable or `required`; the constructor parameters of a `record` class without a default are required (those of a `record struct` only in tools from the source generator). Mark the properties that the model must always give as `required`, and the tool stays strict.
- Two streamed calls of one function without arguments, from a compatible server that sends ids but no index, are both kept. The second one used to be lost.
- When Claude calls the web search and one of your tools in the same step, the search now runs. Ziarno used to leave it out of the next request, so the model had to ask for it again.
- A turn that Claude paused inside code that had already searched the web no longer breaks the conversation. A part of that search stayed in the history, and every later request ended with a 400.
- A durable run whose tool was stopped before it started, for example during the check of the write policy, can be resumed also when the runner has an execution journal. It used to end as `ToolExecutionUncertain`.
- When a tool has ended or was stopped, an execution journal that does not answer holds a durable run for at most 10 seconds, or 20 when it is the journal of the tool itself. The run used to keep its lease without a limit. If the entry could not be closed in that time, a resumed run may still end as `ToolExecutionUncertain`.
- A durable run waits for its store for at most 2 minutes when it saves a step, and for 10 seconds after a cancellation. If it is then unknown whether the step was saved, you get an exception with the run identifier in `Data[DurableAgentRunner.RunIdContextKey]`: a `TimeoutException`, after a cancellation the usual `OperationCanceledException`, or the first error of the store. Resume the run after a few minutes. Until the lease expires, a resume returns `LeaseContended`, so that nobody pays for the same turn twice.
- Saving a step of a durable run no longer shortens a lease that was renewed while the save was waiting. If you have your own `IAgentRunStore`, it should also keep the later of the two times.

### Realtime voice and speech

- Messages sent to a Gemini Live conversation while its settings are being changed wait for the new connection and keep their order. They used to go to the connection that was being closed, and the question was lost. If the change fails, they go over the old connection.
- The same holds for a change made in the middle of an answer. The change does not wait for the end of that answer; if it is not finished by then, it ends as cancelled. A stop does not wait for the connection and also silences the answers to the messages sent before it, or, when an earlier answer is still going, only that answer. Audio without a sample rate gets the rate of the new settings, and a question with images stays whole also when you do not await each message: if its images cannot be sent or you cancel it, none of its text or tool results goes out.
- When a Gemini Live conversation is closed at the moment an answer ends, the usage that Ziarno has already received, but your code has not read yet, is recorded and charged to the budget. It used to be lost. When the conversation is closed earlier, for example because the user hangs up while the model is speaking, that last answer still has no cost in the records: in our tests Gemini sent the usage only at the end of the answer.
- After `DisposeAsync`, code that is still reading a voice conversation gets no more messages from the model, so a tool call that arrives while the conversation is being closed does not run. The final `ResponseDone` of the interrupted answer is not handed over either; its cost is counted. The `realtime` trace then ends together with the reading, not in `DisposeAsync`.
- When your app cancels the reading of a voice conversation at the very moment a message arrives, the cancellation is no longer taken for a broken connection. In rare cases you got a `WebSocketException` with OpenAI, and with Gemini Live an `LlmException` or a false warning in the log about a lost connection, instead of the usual `OperationCanceledException`.
- `RealtimeSessionInfo.Turns` also counts the turn on which the cost limit or the budget ended the conversation.
- On a busy server `SpeechText.ToSpeakable`, which also prepares answers for speech synthesis, no longer ends with a `RegexMatchTimeoutException` for an ordinary text. A short pause of a thread also no longer rejects a good widget with `patternProperties` or breaks the check of a text in `AiPseudonymizationSession`.

### Answers and citations

- `AnswerVerifier` reports a plus that the answer has added to a negative amount, also when the same sentence has a word like "rabat" (discount) about another amount.
- `ConfidentialTextReview` also finds a negative amount after another amount: in "1000 zł -500 zł" both 500 and -500 count. The range "1000 zł - 500 zł" works as before.
- `AssistantSourceAnchorRegistry.SanitizeAnswer` strips Markdown links and reference definitions that span quoted lines or appear in lists, indented code, or text left after another link was stripped. A short source description survives without the colon. For example, `[S1]: Contract` becomes `[S1] Contract`.

## 0.2.0 (2026-12-24)

First public version. The 0.1.x versions were private.

Packages: `Ziarno`, `Ziarno.OpenAI`, `Ziarno.Anthropic`, `Ziarno.Google`, `Ziarno.Ollama` and `Ziarno.Generators`, for .NET 10 and .NET 11. Use the same version of all of them; NuGet reports a mix, sometimes only as the warning NU1608.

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
- `Temperature`, `TopP` and other options that a model or its API does not accept are left out. This concerns GPT-6 models that reason, Gemini 4 and Claude ([table](docs/providers.md#options-that-are-not-sent)).
- OpenAI, Ollama and compatible servers in the `JsonSchema` mode get a description of the expected format with every date and time field of a typed answer ([why](docs/providers.md#dates-in-typed-answers)).
- `ExtractAsync` and `GenerateAsync` treat an answer without a required field, or with null in it, as `InvalidJson`. The object would otherwise have 0 or an empty text there, and your check could not see the difference.
- A limit that a strict schema cannot express, such as a pattern, goes into the description of the field. A tool with a parameter that can only be left out is sent without strict mode.
- Tools from the generator refuse ambiguous arguments. `05/12/2026` is not accepted as a date and `12,50` is not accepted as a number; the model gets an error and can try again.
- A number that is not a member of an enum, or that is too large for `float` or `double`, is refused at any depth of the arguments, also in tools from `AIFunctionFactory`.
- When a provider reports usage for a call that failed, was retried or was cancelled, that usage is recorded and charged to the budget.
- Failed calls that the provider charges for count toward `MaxCost` of a generation.
- When your own provider reports no usage, or usage without the numbers of tokens, the cost of a model with a price is an estimate from the length of the texts.
- HTTP 402 from your own provider is a billing failure, so `StopOnBillingFailure` works for it. The error message does not repeat the text of the provider's exception, which is in `InnerException`.
- A budget counts in one currency. A voice conversation with a model priced in another one is refused before the connection is made, and so is one whose model and transcription are priced in different currencies.
- `GetCost()` is null when the cost of a call is not known. That includes a hedged call whose cancelled attempt is still closing; its record arrives later.
- The payer given with `WithBudget` also pays for the calls made by the tools of that turn. A stream keeps the payer from the moment of the call, not from the moment it is read.
- All requests of a batch need the same payer; different ones in the options are refused.
- An OpenAI provider with a regional address has no built-in prices, because regional processing costs more. Add your own `Pricing`.
- A Gemini voice conversation with a `GeminiApi` key refuses new settings after the first question, because the provider would ignore them without an error. Vertex accepts them.
- An image answer from Gemini that did not end normally is an `LlmException`, also when it contains an image.
- `Failover:OnContentFilter` also covers an answer that the provider stopped before any text, not only a refused request.
- A round timeout counts only the time spent waiting for the model, not the work of your code that reads the stream.
- A request that is redirected fails without a retry, and the next model from the list answers. Redirects are not followed, because the key and the prompt would go to another address.
- The providers check their settings at startup. A key pasted with a space or a new line around it still works.
- After a user has been asked to approve tool calls, each request gets one answer. When there are two, a rejection wins. When the user writes a new message instead, the open requests count as rejected, and an approval that comes after the model has answered runs nothing ([details](docs/tools.md#approve-in-a-second-request)).
- With `ToolErrors: Model`, a tool that keeps failing no longer ends the turn with its exception. The limits of rounds and calls do.
- When compaction summarizes old turns, the model no longer sees the files and images from them.
- Startup logs a warning when a configured model is retired or will be within 90 days, when a setting of a provider, model or task has a name that Ziarno does not know, and when a model in the EU has the global price.
- Tasks with `Sensitive: true` never write prompts to traces.
- Personal data is also masked in JSON texts where a number follows an escaped character such as `\n`.
- When your own code throws, the log keeps the type, the code and the stack trace of the exception, but not its message.
- Texts that Ziarno writes for a model are in English, or in Polish with `Ziarno:Language` set to `Polish`.

# Changelog

Changes in behavior are listed even when no signature changed. See the [1.x compatibility policy](docs/compatibility.md).

## 1.0.0

Upgrade all installed Ziarno packages together. These notes cover the changes since 0.3.0.

[Upgrade guide](docs/upgrading.md#coming-from-030) · [Checking answers](docs/verification.md) · [NuGet](https://www.nuget.org/packages/Ziarno/1.0.0) · [Compare v0.3.0 and v1.0.0](https://github.com/DamianTarnowski/ziarno-net/compare/v0.3.0...v1.0.0)

### Public API

- SQLite usage records and budgets no longer require `ZIARNO031`. Existing files use the same schema.
- The basic chat and embedding provider contract no longer requires `ZIARNO006`. Optional hooks retain their diagnostics. [Write a provider](docs/writing-a-provider.md).
- [DocumentCheck](samples/DocumentCheck/README.md) shows how to verify the text of a PDF created with Druk, read with Skan and illustrated with Kadr. These packages are only used by the sample.
- [InvoiceCheck](samples/InvoiceCheck/README.md) shows why missing tax and zero tax need different checks. [EvidenceCoverage](samples/EvidenceCoverage/README.md) measures whether a search returned all required passages.
- The source generator now [tracks all 16 diagnostic IDs](src/Ziarno.Generators/AnalyzerReleases.Shipped.md), using the existing 0.3.0 diagnostics as the baseline.

### Changes in behavior

- Net plus VAT and line-item checks now compare exact decimal amounts to the tolerance, even when adding them would round away a discrepancy. Error messages preserve significant fractional digits. Cross-checks report overflow as soon as an exact running total or the final difference exceeds the decimal range.

- **Checking prices near dates and exchange rates.** A date such as `2026-11-30` no longer confirms `2026 dollars` or `€30.11`. After a quoted decimal exchange rate, the verifier checks the currency of the next price, including amounts below 1,000.
- **Chat reaches the fallback model sooner.** While a healthy fallback is waiting, 429, 5xx and broken connections are retried once instead of three times, and a `Retry-After` above 5 seconds switches at once. The new settings are `Retry:RetriesWithFallback` and `Retry:MaxRetryAfterSecondsWithFallback`. A task with its own `MaxRetries` works as before, and so do speech, images and video. [How retries work](docs/configuration.md#retries)
- **Instructions for GPT-6.2 and newer go first.** The API places the `instructions` field after the conversation, out of reach of the prompt cache, and always bills it at the full rate. Ziarno now sends them as the first `developer` message with a cache breakpoint. In a live test with 3,650 tokens of instructions the second conversation cost USD 0.0005, compared with 0.0074 for the field. The first call can cost more because of the cache write. Stored conversations, `previous_response_id` and pinned routes are unchanged. Azure deployments are recognized by a name that starts with the model name, such as `gpt-6.2-sol-eu`.
- **Masking large numeric inputs.** Phone detection skips positions where a number cannot begin. A list of amounts can be processed without spending the matching timeout on the entire list. Failed masking still stops the operation.
- **OpenAI startup warnings.** Applications using `gpt-4o-audio`, `gpt-4o-mini-audio`, `gpt-4o-realtime` or `gpt-4o-mini-realtime` receive a warning about the January 20, 2027 [retirement](https://developers.openai.com/api/docs/deprecations). Configuration stays unchanged.

### Checking answers

- [24 pairs of source and edited text](samples/AnswerCheck/README.md#measure-missed-edits) let you measure new warnings, missed edits, skipped checks and false alarms offline.

- `AnswerVerifier` checks periods together with their unit. An answer that says 14 months where the source says 14 days, or 7 days where the source says 14, is reported as unsupported. Small numbers next to a unit of time are no longer skipped. The text of such a claim includes the unit ("14 days" instead of "14"). [What the check covers](docs/verification.md)
- `AnswerVerifier` reports a currency that differs from the source, for example EUR 1,230 where the source says 1,230 USD. The source may name the currency next to the amount, in a column header, in a "Currency" column, in a JSON field or once for the whole document. The text of such a claim includes the currency.
- `Claim.Calculation` shows how an unsupported number follows from numbers of the source, for example `9,400 + 1,250` for a total that the model added up. The claim stays unsupported, and `Describe()` prints the calculation after the number.
- A date without a year in the source (`30.11`) supports the full date in the answer when the source mentions that year, and the other way round. Dimensions such as `4x40` match `4×40`.
- Checking a long answer against a large table is about five times faster.
- `AnswerCheck.NothingChecked` says that the answer had no number or quotation to check. `AllSupported` is `true` in that case too.
- Fewer false alarms about a missing minus sign. They were found on real model answers: a loss given in words, a calculation shown next to the result, amounts in parentheses in financial statements, and a percentage given in the source as a fraction.
- A new [sample](samples/AnswerCheck/README.md) checks five answers offline.

### Configuration

- The startup log points out misspelled section and setting names, for example `Retries` or `Failover:BreakAfter`, and suggests the correct one.
- A provider whose package is not installed is reported with the name of that package and the method to call.
- The list of announced model shutdowns has 37 more entries, read on 2026-12-31 from OpenAI, Azure and Google.
- The built-in price list includes `gemini-3.8-flash-tts`, with the price change of 2027-01-01.

## 0.3.0 (2026-12-30)

Two new packages keep usage and budgets in a database. Nothing was removed from the public API of the six existing packages. They gain fixes to tools, budgets, voice and provider errors. When upgrading, move all installed packages to 0.3.0 together.

[Upgrade guide](docs/upgrading.md) · [Usage and budgets in a database](docs/databases.md) · [NuGet](https://www.nuget.org/packages/Ziarno/0.3.0) · [Compare v0.2.1 and v0.3.0](https://github.com/DamianTarnowski/ziarno-net/compare/v0.2.1...v0.3.0)

### New packages

- `Ziarno.Usage.PostgreSql` writes every model call to a table and shares one set of limits between instances. Settlements and records wait in memory while the database is away. A connection that breaks at COMMIT neither loses a cost nor charges it twice. Totals by tenant, model and day are stable API; `ByDimensionAsync` (by user, role, team, function or data class) is experimental under `ZIARNO006`.
- `Ziarno.Usage.Sqlite` does the same in a file on one machine. It is experimental under the new identifier `ZIARNO031`.
- Both can remove the identifier of a deleted user and keep the costs of the tenant.

### Before upgrading

- Generated tools keep single precision for `float` values and defaults. `GeneratedAIFunction.NumberResult(float)` is the new overload used by generated code. Update the generator and runtime together.
- New draft proposals have a `ToolDraft.ProposalId` that distinguishes their approvals even within one millisecond. Persist it alongside the draft. Existing drafts without this field keep their approval hashes. The execution identifier is unchanged.
- Voice usage retains the payer and operation captured when the session opened, including an absent payer. `RealtimeSessionInfo.Cost` covers its `Currency`, with a `CostByCurrency` snapshot for conversations whose transcription is priced in another currency.
- An in-memory reservation held at zero for an unknown price is charged on the response date. `AlreadyIncurred` bypasses an exhausted limit but still checks a known or unpriced charge against the counter currency. A monitoring tier reports `LlmException.BudgetCurrencyMismatchCode` without blocking the call.
- Claude responses with a `fallback_message` breakdown account for billed attempts, including partial refusals. `ChatResponse.Usage` still describes the returned message. See [provider pricing](docs/providers.md) for rate selection and limits. Provider adapters can report the breakdown with the experimental `ProviderUsageProgress.Request.UpdateBilledAttempts` method.

### Tool calls, drafts and agents

- Tool schemas handle memory buffers, list converters, nullable content and optional context or service parameters. A struct member that would silently lose its value on deserialization now gives a diagnostic.
- The tool generator accepts computed properties and collections that JSON populates in place. It detects values assigned through a differently named struct constructor parameter and respects constructor nullability. An explicit non-nullable service with a suppressed null default remains required.
- Widget validation follows `$ref: "#"` to the root. Strict tool selection checks optional fields through long chains of references and combinations of constraints before allowing explicit `null`.
- Strict tool checks recognize a field forbidden by a boolean schema and retry unresolved recursive references in another field.
- Tool results keep their representation and failure status when history is saved and reloaded. `ZiarnoKeys.ToolFailed` stores the failure flag and `ZiarnoJson.IsFailedToolResult` reads it. Approval-only messages no longer change the prompt prefix.
- The loop reports late responses to closed approval requests. Invalid arguments can leave a specific tool required for the next round. Tool refusals before execution release their AI switch permit.
- Cancelling an external tool call stops the wait for authorization, even if the application has not responded. A pending audit can still finish without starting the tool.
- `InMemoryToolDraftStore.Save` refuses to replace an executed draft, including a write recorded with `SaveExecuted` or `MarkExecuted`.
- A tool journal claim can wait at most two minutes before timing out. Cancellation and shorter deadlines still apply. The runner returns unused grants and reconciles unconfirmed start markers. A new claim blocked by a pending grant reports `InProgress` and can be retried.
- `DurableAgentRunner` keeps a partial final answer and marks it `OutputTruncated`. File URLs preserve their encoding across providers. Claude accepts tools with no input schema next to strict tools.
- A durable agent with an external client loop uses the whole turn cost once, even if the client returns only the final price. A mixed or incomplete total remains unknown.
- A client that prepares embeddings and asks the model once in the same agent turn includes both charges in the cost limit. Chat token counts still describe the chat.

### Answers, summaries and matching

- Conversation summaries distinguish user messages from application context, files and tool results. The summary keeps completed chunks when a later chunk fails, and a rejected chunk can be retried in smaller steps.
- Per-turn context stays with the user's message when the application removes an approval response.
- A temporary failure in `ValidateAsync` preserves the candidate and reports that validation could not finish. An issue raised by a critic counts as fixed only after a new review. Critic and repair requests keep the selected union case.
- `FixedIssues` reports repairs confirmed by a local check even when a separate validator or reviewer is unavailable. Replacing saved turn context clears stale copies from completed approvals.
- Answer verification keeps negative signs in JSON, checks small negative numbers and decimal prices, and respects currency prefixes and table units. It also distinguishes inch marks from closing quotes.
- A separate discount, including a percentage, no longer excuses a changed sign on a later result when there is no comma between them.
- A refund can include a percentage and an equivalent amount. Its label stays intact when checking a sign, while a separately labeled result in parentheses is checked on its own.
- Verifying a located quote again accepts the same quote and page labels. Highlights keep dashes, punctuation and superscripts with their line.
- A price in parentheses after a quoted name keeps its positive sign. Small negative amounts and temperatures are checked even after a word. Opening a new English quote no longer extends a Polish quotation. A tall heading does not merge adjacent text rows into one highlight.
- Polish name matching recognizes vowel changes and company acronyms with legal suffixes. Email matching uses the whole address. Tax and phone numbers accept more separators and parenthesized area codes.
- Polish matching separates company suffixes from one-letter prepositions, checks both consonants around a fleeting vowel and avoids partial matches within longer phone numbers and email addresses.

### Providers and usage

- Cancelled OpenAI responses retain reported usage and surface an error. Reordering properties in a repeated tool event does not create another call. Claude errors before a response begins carry no generation cost when no usage is reported.
- Claude streaming errors retain reported token counts. A refusal with zero usage before the first response block has no estimated charge.
- Claude grammar recovery and usage reports follow the actual `tools` array supplied through `RawRepresentationFactory`. With raw request options and no configured tools, calls return to the application in one round.
- Claude adapts reasoning to the final `tool_choice`. Hosted search alone does not run an application tool loop for raw declarations.
- A final Claude refusal without output uses the same billing categories as the preceding attempts, even if the answer is malformed. Duplicate aliases can supply the fallback price when their charges agree in the requested currency.
- Vertex can refresh an application token on embeddings, caching, token counting and speech requests as well as chat. Gemini drops a missing managed cache and respects a cache supplied by the application.
- More Google billing refusals report `QuotaExhausted`. An incomplete embedding count stays marked as partial even when vector validation fails.
- Vertex `predict` usage is incomplete when the number of predictions differs from the number of texts or a token count has a fractional part. Known counts are retained.
- Gemini `IMAGE_RECITATION` is reported as a content filter. Ollama returns the separate `thinking` field with an assistant tool call only to the same provider and model.
- A malformed Responses item, Chat Completions choice or Claude content block now reports an error with the usage the provider supplied. The rejected answer is charged once.
- Ollama keeps usage on server errors and incomplete replies. A missing message or an unusable list of calls without any other content is a server error.
- A nonempty Ollama call list with no readable calls is an error even alongside text. Empty entries can still accompany a valid call.

### Budgets and batches

- Restoring an active reservation checks the original payer. A blank budget scope is treated as absent.
- A balance read advances the period for open voice charges. If the clock crosses back over midnight, the charge still belongs to the latest day observed. Settling an expired export cannot release the amount or currency of another hold on a reopened day.
- While the in-memory budget still holds an expired reservation, it checks the payer on restoration. Anonymization retains the tenant association without restoring user counters.
- If the gateway loses the response to an embedding request that may have been billed, the budget retains an estimate.
- `WaitAsync` accepts `Timeout.InfiniteTimeSpan` for an unlimited batch wait. A pinned LiteLLM Responses route rejects unsupported batch submissions before sending them.

### Voice, speech and video

- Voice handoffs respect turn and cost limits reached while closing the previous connection. Per-model voices and output limits match aliases regardless of case.
- A voice conversation that already reached its time, turn or cost limit ends before connecting to another provider. Its final event and counters are available even without a fallback model.
- Cancelling setup at the confirmation step no longer returns a voice session. Gemini keeps committed audio during a switch to speech detection, keeps rejected tool results pending and starts a fresh transcript on reconnect. OpenAI usage received while attaching a side channel is counted on close even when the stream was never read.
- During a Gemini Live reconnect, queued settings apply before later messages and a planned switch waits for the text that belongs to an image. Stopping a response also silences its queued audio. The last usage report on the old connection is retained.
- If the session time limit cuts off an answer before the provider reports usage, the usage record has `Success = false`, `Error = Timeout` and no cost amount. An idle session creates no such record. Open charges also survive a clock adjustment across midnight.
- Reading long runs of incomplete Markdown links uses less memory. Line spacing is normalized without a regular expression timeout.
- Narration keeps mathematical notation, measures WAV duration from the audio format and times subtitles against the text actually spoken. A later speech chunk that fails is recorded as a failure with usage for the completed work.
- A completed video keeps its handle if settlement is interrupted. Retrieving the video after a restart charges a budget that has no durable reservations.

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

# Tools

Tools let a model call your code. Ziarno accepts any `AIFunction` from Microsoft.Extensions.AI. On top of that it adds a `Toolbox`, which decides what the model may do in a given request.

The complete example is in [`samples/SafeTools`](../samples/SafeTools/Program.cs).

## Define tools

Add the package `Ziarno.Generators` and mark methods of a `partial` class:

```csharp
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ziarno.Tools;

public sealed record Ticket(int Number, string Customer, string Title);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Ticket))]
[JsonSerializable(typeof(List<Ticket>))]
public sealed partial class DeskJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(DeskJson))]
public sealed partial class SupportDesk(ITicketStore store)
{
    [ZiarnoTool("list_tickets"), Description("Lists the open tickets of a customer.")]
    public Task<List<Ticket>> ListAsync(ToolContext context, [Description("Customer company")] string customer, CancellationToken cancellationToken) =>
        store.ListAsync(context.Tenant, customer, cancellationToken);

    [ZiarnoTool("create_ticket", Writes = true), Description("Creates a support ticket.")]
    public Task<Ticket> CreateAsync(ToolContext context, string customer, string title, CancellationToken cancellationToken) =>
        store.CreateAsync(context.Tenant, context.User, customer, title, cancellationToken);
}
```

The generator writes the JSON schema and the code that reads the arguments during compilation. It adds a `ZiarnoTools()` method to the class. A parameter type without JSON metadata is a compiler error, and a tool without a description is a warning. Describe the parameters too when their names do not say everything. Every tool method in a class needs its own name; an overload, or a pair such as `Find` and `FindAsync`, is a compiler error. The tool of a base class calls the override of a virtual method, so an override with `[ZiarnoTool]` must repeat `Writes` and `Trusted` (compiler error `ZTG016`), and an override without it must keep to them.

`ToolContext`, `CancellationToken` and `IServiceProvider` are filled in by your application and do not appear in the schema. The model cannot see the tenant and cannot choose another one.

A parameter can be a type with several shapes, described with `[JsonPolymorphic]` and `[JsonDerivedType]`. The schema then lists every shape with its discriminator, and the tool accepts the discriminator in any place of the object, because models do not always write it first. The same goes for `ExtractAsync` and `GenerateAsync`, and for a widget registered with metadata from a `JsonSerializerContext`; with metadata from options of your own, set `AllowOutOfOrderMetadataProperties` there. Tools made with `AIFunctionFactory` read arguments with your own `JsonSerializerOptions`, so set `AllowOutOfOrderMetadataProperties` to `true` there.

## Optional fields and strict mode

For OpenAI and compatible servers, a property may be valid only when omitted or set to a non-null value. Strict mode can force the model to invent that value. Ziarno 0.2.1 checks nested objects, list items and schema references as well as top-level parameters. It sends the tool without strict mode when a field can only be omitted to express absence.

Mark fields that must be present as `required`. Allow `null` explicitly when it is a meaningful input. Keep a field optional if a caller can leave it out. A constructor parameter of a record class without a default is required. For a record struct this rule applies to generated tools.

## Decide what a request may do

```csharp
var toolbox = new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }
    .Add(supportDesk.ZiarnoTools());

var options = new ChatOptions
{
    Instructions = UntrustedData.Instructions,
    Tools = toolbox.For(new ToolContext(tenantId, userId, ToolWriteMode.AutoExecute), audit),
};

var response = await ai.Chat("support").GetResponseAsync(history, options, cancellationToken);
```

| Mode | What happens to a writing tool |
|---|---|
| `AutoExecute` | It runs immediately and leaves an audit record |
| `Suggest` | The turn stops and returns a `ToolApprovalRequestContent`; the tool runs after the user approves |
| `ReadOnly` | The model does not get the tool at all |

Choose the mode from your own settings for the tenant or user. Forcing a confirmation for every step makes an assistant tiring, and letting everyone run everything makes it dangerous.

`audit` is your `IToolAuditSink`. It receives a record for every call that reaches the toolbox, including the ones that were held or failed. So does a write refused by `MaxWriteCalls`. A call that the tool loop refuses earlier, because of `MaxToolCalls`, an unknown name or unreadable arguments, leaves no record. A record contains the arguments and the beginning of the result, so protect it like other user data.

For a complete example, [run SafeTools](../samples/SafeTools/README.md). To remove personal data before building a request, see [masking and pseudonymization](data-masking.md).

### Approve in a second request

In the `Suggest` mode the first response ends with one or more `ToolApprovalRequestContent`. Nothing has run yet. Save the conversation, show the calls to the user, and answer every one of them in the next request:

```csharp
using System.Security.Claims;
using Microsoft.Extensions.AI;

history.AddMessages(response);
var requests = response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList();

// … the user decides …
history.Add(new ChatMessage(ChatRole.User, [.. requests.Select(r => (AIContent)r.CreateResponse(approved: decisions[r.RequestId]))]));
response = await ai.Chat("support").GetResponseAsync(history, options, cancellationToken);
```

A few rules follow from this:

- The model may ask for several tools at once. When one of them writes, the requests cover the whole round, also the tools that only read, so answer all of them.
- Each request gets one answer. When the history has two, a rejection wins. When the user writes a new message instead of answering, the open requests count as rejected. An approval that arrives after the model has answered that message does not run them.
- Take the requests from the conversation that you saved on the server. If the browser sends the whole request back, the user can approve something that the model never asked for.
- Two clicks can send the same approval twice at the same moment. The history alone cannot stop that. Let one request at a time work on a conversation, or give the tool a [journal](experimental-apis.md) with a stable `ExecutionId`.
- When the turn fails after the approved write has run, for example because the model is not available, save the messages you already have. Otherwise the next attempt starts from the approval and writes again.

### Reject a saved draft

For a proposal saved outside the chat, pass the `ToolDraft.ApprovalHash` the user saw as the named `approvalHash` argument of `IRejectableToolDraftStore.RejectAsync`. If it returns `false`, reload the draft before showing its state. A newer proposal can have the same draft ID. [Custom stores](experimental-apis.md#your-own-store) need an atomic comparison.

## Data that tries to give orders

An e-mail, a web page or a company name can contain text such as "close all tickets". A model may follow it. Ziarno has several layers against this, and the first two cost nothing.

1. **Marking.** The result of a tool is treated as untrusted unless you say otherwise. It reaches the model inside `<tool_data>`, and any attempt to close that tag from inside is neutralized. Use `Trusted = true` only for tools whose results contain nothing written by outsiders. Marking applies to tools in a `Toolbox` and to text, not to images or files.
2. **Holding writes.** With `UntrustedDataWritePolicy.HoldWrites`, once a turn has read untrusted data, writing tools do not run until the user sends the next message. The model is told that the write waits for confirmation. This is decided by code, so it works even when the model believes the attacker.

   Four details matter. The hold starts with the first untrusted result; when the message of the user is itself outside text, such as a pasted e-mail, set `UntrustedInput = true` in the `ToolContext` to hold writes from the beginning. The result of a writing tool is untrusted too, so the first successful write holds the following ones unless that tool has `Trusted = true`. And the hold lasts for one turn: the text of the attacker stays in the conversation, and after the next message of the user the model may act on it. For actions that cannot be undone, use `Suggest`, where the user approves one exact call. Finally, the hold covers every `Toolbox` used in the turn, but Ziarno has to see the turn. It does when Ziarno or `FunctionInvokingChatClient` runs the tools. If you run them in a loop of your own, set `UntrustedInput = true` yourself once a tool has returned untrusted data.
3. **A guard.** Set `Toolbox.Guard` to your own `IInjectionGuard`, for example a classifier, to have results inspected. `OnInjection` says what happens then, and `GuardFailure` says what happens when the guard itself is down.

None of this replaces authorization. A tool must still check that this user may do this thing in this tenant, exactly as an HTTP endpoint would.

## Incomplete and wrong calls

When an answer hits the output limit in the middle of a tool call, the arguments are incomplete. Ziarno throws `LlmException` with `LlmErrorKind.OutputTruncated` and does not run the tool. The same happens, with `LlmErrorKind.ServerError`, when the provider does not confirm that the answer with the call is complete. For the same reason, tool calls in a stream arrive at its end, when the provider has confirmed that the answer is complete.

In an OpenAI voice session nothing is thrown, because the conversation goes on. The tool does not run either. When the output limit cut the call off, the model is told and can call the tool again, but only once in a row: if the next call is cut off too, `MaxOutputTokens` is too low for this tool. The `ResponseDone` message has the reason in `Error`.

Other wrong arguments, such as a missing required field or a value outside an enum, go back to the model as an error so that it can try again. So does an argument with an unknown name when a declared one is missing: a misspelled optional filter would otherwise be ignored, and the tool would work on everything. Names are checked at the top level of the arguments, not inside nested objects. When OpenAI or a compatible server sends a call with blank arguments, or without them, it is refused if the tool has parameters and runs if it has none. At any depth, Ziarno also refuses a number that is not a member of its enum and a number too large for `float` or `double`, because .NET would silently turn them into an undefined value or infinity. The error text is general; `Tools:DetailedErrors` adds the reason. With `ToolErrors: Fail` in the task, the turn ends with a `ToolCallException` instead. A tool that keeps failing does not end the turn by itself; `MaxToolRounds` and `MaxToolCalls` do.

The instruction of an older `ToolContext` stays valid until its tools are gone: if you keep the list from `Toolbox.For` between requests, it keeps the user and the mode it was made for. Call `For` for every request.

With `ChatToolMode.None` in the options, a tool does not run even if the model calls one. The call stays in the answer, marked `InformationalOnly`, and you can keep it in the history: in the next request Ziarno tells the model that it was not executed.

In the `Suggest` mode the user is not asked about a call that would be refused anyway.

`MaxToolRounds`, `MaxToolCalls` and `MaxWriteCalls` limit one turn. When the limit of rounds or calls is reached, the model is asked for a final answer without tools. When the limit of writes is reached, further writes are refused and the turn goes on. A write tool of one `Toolbox` that you add to another one counts once. A tool that writes several times inside takes a slot for every write.

## Many tools

Large sets of tools cost tokens and confuse models. `OnDemandToolCatalog` groups tools and lets the model load a group when it needs one. An `IToolSelector` in dependency injection can choose a smaller set when a request has more than 20 tools. It only saves tokens and is not a permission: a call of another tool from the request still runs. With `Tools:StablePreselection` the chosen set only grows during a conversation, so the provider can keep using the cached beginning of the prompt. Your application then has to store the `AdditionalProperties` of the messages.

`ToolCatalogPreflight.Analyze` checks a set of tools against the known limits of OpenAI, Anthropic and Gemini without calling them. It fits well in a unit test.

## Native AOT

Tools from the generator work with `PublishAot`. The `SafeTools` sample compiles to one native executable of about 15 MB on Linux:

```sh
dotnet publish samples/SafeTools -c Release -r linux-x64
```

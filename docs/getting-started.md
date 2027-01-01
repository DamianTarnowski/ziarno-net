# Getting started

This guide builds a small web service with Ziarno 1.0.0 and the .NET 10 or .NET 11 SDK. Use an OpenAI API key for the live request. You can also [check startup without a key](#check-startup-without-a-key) or [run a budget offline](../samples/Budget/README.md). Already on 0.2.x? [Upgrade all installed packages together](upgrading.md).

## Create the project

```sh
dotnet new web -o AskService
cd AskService
dotnet add package Ziarno --version 1.0.0
dotnet add package Ziarno.OpenAI --version 1.0.0
```

For the live request, store the key in development user secrets. Skip these two commands for the startup check.

```sh
dotnet user-secrets init
dotnet user-secrets set "Ziarno:Providers:openai:ApiKey" "<key>"
```

## Describe the task

Put this in `appsettings.json`:

```json
{
  "Ziarno": {
    "UseKnownPricing": true,
    "Providers": {
      "openai": { "Type": "OpenAI" }
    },
    "Models": {
      "small": { "Provider": "openai", "Model": "gpt-6-luna", "Reasoning": "low" }
    },
    "Tasks": {
      "assistant": {
        "Model": "small",
        "Instructions": "Answer briefly.",
        "MaxOutputTokens": 500
      }
    }
  }
}
```

There are three levels. A provider is an account and an address. A model is a name you choose (`small`) for a model at that provider. A task is something your application does. Code only knows the task.

## Use it

`Program.cs`:

```csharp
using Microsoft.Extensions.AI;
using Ziarno;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddZiarno(builder.Configuration).AddOpenAI();
var app = builder.Build();

app.MapPost("/ask", async (Question question, IZiarno ai, CancellationToken cancellationToken) =>
{
    var response = await ai.Chat("assistant").GetResponseAsync(question.Text, cancellationToken: cancellationToken);
    return Results.Ok(new { answer = response.Text, model = response.GetModelAlias(), cost = response.GetCost() });
});

app.Run();

internal sealed record Question(string Text);
```

## Check startup without a key

Ziarno checks credentials at startup by default. To test the local route without a key, run the following command from the project directory. The override applies only to this run.

```sh
dotnet run -- --urls http://localhost:5080 --Ziarno:FailOnMissingCredentials=false
```

In a second terminal, run `curl -i http://localhost:5080/ask`. Expect HTTP `405` and `Allow: POST`. A GET cannot invoke the handler. This checks startup and routing only. Stop the service with Ctrl+C.

## Ask the model

Once you have set the key, run `dotnet run -- --urls http://localhost:5080` from the project directory with the default credential checks. In a second terminal, send a POST. This request can incur a charge.

```sh
curl http://localhost:5080/ask -H "Content-Type: application/json" -d '{"text":"What is sourdough?"}'
```

`ai.Chat("assistant")` returns a normal `IChatClient`, so streaming, tools, images and typed answers work as described in the [Microsoft.Extensions.AI documentation](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai). You can also inject the client directly with `[FromKeyedServices("assistant")] IChatClient chat`.

## Get a typed answer

```csharp
var response = await ai.Chat("assistant").GetResponseAsync<Invoice>(invoiceText);
Invoice invoice = response.Result;

public sealed record Invoice(string Number, DateOnly IssuedOn, decimal TotalDue, string Currency);
```

`Result` throws when the answer is not such an object, for example because the output limit cut it off. Use `TryGetResult` and look at `FinishReason` when this can happen. The JSON schema comes from the record. For documents where a mistake is expensive, use `ExtractAsync`: your code checks the result, and a second model reads the document again when the check fails. The example assumes two more tasks in the configuration, each with a different model.

```csharp
using System.Text.Json;
using Ziarno.Extraction;

var result = await ai.ExtractAsync<Invoice>(
    [new ChatMessage(ChatRole.User, invoiceText)],
    invoice => invoice.TotalDue > 0 ? [] : [new ExtractionIssue("TotalDue", "The total must be positive.")],
    JsonSerializerOptions.Web,
    new ExtractionOptions { Tasks = ["read-invoice", "read-invoice-second-opinion"] });

if (result.HasErrors)
{
    // show the document to a person, together with result.Issues
}
```

The second model does not see the first result or the list of errors. Asking a model to fix a checksum teaches it to invent a number that passes.

With Native AOT, pass options with your own `JsonSerializerContext` instead of `JsonSerializerOptions.Web`, also to `GetResponseAsync<T>`.

## Handle errors

Every provider error arrives as an `LlmException` with a `Kind`, after retries and fallback models have been tried:

```csharp
try
{
    var response = await ai.Chat("assistant").GetResponseAsync(question);
}
catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
{
    // tell the user that the limit has been reached; ex.Budget has the details
}
catch (LlmException ex) when (ex.Kind is LlmErrorKind.RateLimited or LlmErrorKind.Unavailable or LlmErrorKind.ServerError or LlmErrorKind.Timeout
    or LlmErrorKind.QuotaExhausted or LlmErrorKind.Unauthorized)
{
    // no model could answer: try again later, and look at the log when it repeats
}
```

## Check a deployment

`CheckAsync` sends a very short question to every task and tells you what does not work: a wrong key, a missing deployment, a task answered only by its fallback. Run it after a deployment or from an admin page. It costs as much as one short question to each task, instructions included, usually a fraction of a cent. A fallback model is called only when the ones before it do not answer, so a mistake in it stays hidden; to check it, put it into a task of its own.

```csharp
foreach (var check in await ai.CheckAsync())
{
    Console.WriteLine($"{check.Kind} {check.Name}: {(check.Ok ? $"answered by {check.AnsweredBy}" : check.Error)}");
}
```

`builder.Services.AddZiarnoHealthChecks()` adds a health check that reports the current state of the models without calling them.

## Cache answers

`IChatClient` from Ziarno works with the caching client of Microsoft.Extensions.AI. Its key is made of the messages and the options, and the task is in neither of them, so add it. Otherwise two tasks with different instructions could share an answer.

```csharp
var cached = new DistributedCachingChatClient(ai.Chat("assistant"), cache) { CacheKeyAdditionalValues = ["assistant"] };
```

An answer from the cache still has the cost of the call that made it.

## Next

- [Configuration](configuration.md): fallback models, limits, data residency
- [Tools](tools.md): let the model call your code
- [Costs and budgets](budgets.md)
- [Mask personal data](data-masking.md)
- [Run the console samples](../samples/Quickstart/README.md)

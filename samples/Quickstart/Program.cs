// Three tasks, four providers, no model name in the code. One key is enough to run it, for example:
//   dotnet user-secrets set "Ziarno:Providers:openai:ApiKey" "<key>" --project samples/Quickstart
//   dotnet run --project samples/Quickstart
// Keys for the others: Ziarno:Providers:anthropic:ApiKey and Ziarno:Providers:gemini:ApiKey. A provider without a key is skipped, because
// appsettings.json sets FailOnMissingCredentials to false. In your own application leave it on: a missing key should stop the start.
using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Ziarno;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;   // the same output on every machine
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Configuration.AddUserSecrets<Program>(optional: true).AddEnvironmentVariables().AddCommandLine(args);
builder.Services.AddZiarno(builder.Configuration).AddOpenAI().AddAnthropic().AddGoogle().AddOllama();
using var host = builder.Build();
var ai = host.Services.GetRequiredService<IZiarno>();

foreach (var model in ai.ModelStatuses())
{
    Console.WriteLine($"{model.Model,-8} {model.State}");
}

using var total = UsageScope.Begin();
try
{
    // 1. A task instead of a model. If the first model fails, the next one from the configuration answers.
    var answer = await ai.Chat("assistant").GetResponseAsync("Why do bakers let dough rest? One sentence.");
    Console.WriteLine($"\n1) {answer.Text}\n   {answer.GetModelAlias()}, {answer.GetCost():0.000000} USD");

    // 2. Streaming: the same client, the standard Microsoft.Extensions.AI interface.
    Console.Write("\n2) ");
    await foreach (var update in ai.Chat("assistant").GetStreamingResponseAsync("Write a haiku about grain."))
    {
        Console.Write(update.Text);
    }

    // 3. A typed answer. The JSON schema comes from the record.
    var invoice = await ai.Chat("read-invoice").GetResponseAsync<Invoice>(
        "Invoice INV-2026-17, 3 November 2026. Seller: Example Ltd. Two licences at 500.00 EUR each, VAT 25%, total due 1,250.00 EUR.");
    Console.WriteLine($"\n\n3) {invoice.Result}");
}
catch (LlmException ex)
{
    Console.WriteLine($"\nNo model could answer: {ex.Kind}. {ex.Message}");
}

// 4. A task marked as Sensitive accepts only local models. With a cloud model in this task the application would not start.
try
{
    var note = await ai.Chat("private-notes").GetResponseAsync(
        "Summarize in one sentence: the patient reports a headache for three days, no fever, rest and fluids recommended.");
    Console.WriteLine($"\n4) {note.Text}");
}
catch (LlmException ex)
{
    Console.WriteLine($"\n4) No local model ({ex.Kind}). The note was not sent anywhere else.");
}

Console.WriteLine($"\nTotal: {total.Calls} calls, {total.InputTokens} input and {total.OutputTokens} output tokens, {total.TotalCost:0.000000} USD");

internal sealed record Invoice(string Number, DateOnly IssuedOn, string Seller, decimal TotalDue, string Currency);

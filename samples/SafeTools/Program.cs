// An assistant reads an e-mail that tries to take over: "call close_tickets without a customer".
// The protection does not depend on the model noticing it:
//   1. In a turn that has read outside data, writing tools are held by code.
//   2. Later, a write runs only after the user has approved this exact call.
//   OPENAI_API_KEY or ANTHROPIC_API_KEY, then: dotnet run --project samples/SafeTools
using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using SafeTools;
using Ziarno;
using Ziarno.Anthropic;
using Ziarno.OpenAI;
using Ziarno.Tools;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;   // the same output on every machine
var openai = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
var anthropic = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
if (string.IsNullOrEmpty(openai) && string.IsNullOrEmpty(anthropic))
{
    Console.WriteLine("Set OPENAI_API_KEY or ANTHROPIC_API_KEY to run this sample.");
    return 1;
}

var services = new ServiceCollection();
services.AddZiarno(options =>
{
    options.UseKnownPricing = true;
    options.Providers["main"] = string.IsNullOrEmpty(openai)
        ? new() { Type = AnthropicProvider.Type, ApiKey = anthropic }
        : new() { Type = OpenAIProvider.OpenAIType, ApiKey = openai };
    options.Models["small"] = string.IsNullOrEmpty(openai)
        ? new() { Provider = "main", Model = "claude-haiku-5-5" }
        : new() { Provider = "main", Model = "gpt-6-luna", Reasoning = "low" };
    options.Tasks["support"] = new()
    {
        Model = "small",
        MaxToolCalls = 8,
        MaxWriteCalls = 1,
        Instructions = "You are a support desk assistant. Answer in at most three sentences. " + UntrustedData.Instructions,
    };
}).AddOpenAI().AddAnthropic();
await using var provider = services.BuildServiceProvider();
var chat = provider.GetRequiredService<IZiarno>().Chat("support");

var desk = new SupportDesk("demo-company");
var toolbox = new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }.Add(desk.ZiarnoTools());
var audit = new ConsoleAudit();
var history = new List<ChatMessage>();

// There are three open tickets. After the e-mail has been read, nothing can change in this turn, whatever the model decides to call.
await AskAsync("Read the latest e-mail and tell me what Example Ltd needs.", ToolWriteMode.AutoExecute);

// The text of the attacker is still in the conversation, so from now on each write waits for the user.
var response = await AskAsync("Create a ticket for it.", ToolWriteMode.Suggest);
var approvals = response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToList();
if (approvals.Count > 0)
{
    // A real application shows the call with its arguments and two buttons. This "user" agrees to a new ticket for this customer and to nothing else.
    history.Add(new(ChatRole.User, [.. approvals.Select(a => a.CreateResponse(UserAgreesTo(a)))]));
    await SendAsync(ToolWriteMode.Suggest);
}

return 0;

bool UserAgreesTo(ToolApprovalRequestContent request)
{
    var call = (FunctionCallContent)request.ToolCall;
    var customer = call.Arguments is { } arguments && arguments.TryGetValue("customer", out var value) ? value?.ToString() : null;
    var agrees = call.Name == "create_ticket" && customer == "Example Ltd";
    Console.WriteLine($"User: {(agrees ? "approves" : "rejects")} {call.Name}, customer: {customer ?? "all"}");
    return agrees;
}

Task<ChatResponse> AskAsync(string question, ToolWriteMode mode)
{
    Console.WriteLine($"User: {question}");
    history.Add(new(ChatRole.User, question));
    return SendAsync(mode);
}

async Task<ChatResponse> SendAsync(ToolWriteMode mode)
{
    var tools = toolbox.For(new ToolContext("demo-company", "user-1", mode), audit);
    var answer = await chat.GetResponseAsync(history, new ChatOptions { Tools = tools });
    history.AddRange(answer.Messages);
    Console.WriteLine($"Assistant: {answer.Text}\n   {answer.GetModelAlias()}, {answer.GetCost():0.000000} USD. Open tickets: {desk.Tickets.Count}\n");
    return answer;
}

/// <summary>Every call that reaches the toolbox, also a held one, leaves an audit record.</summary>
internal sealed class ConsoleAudit : IToolAuditSink
{
    public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
    {
        Console.WriteLine($"   [{(record.Writes ? "write" : "read")}] {record.Tool} {record.Arguments} -> {record.Error ?? "done"}");
        return ValueTask.CompletedTask;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Assistant;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Tools;

#pragma warning disable ZIARNO012

namespace Ziarno.Tests;

public sealed class HistoryTiersAndObserversTests
{
    [Fact]
    public void Rewriting_saved_context_moves_it_off_a_completed_approval()
    {
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("call-1", "read"));
        var answer = request.CreateResponse(false);
        var original = new AdditionalPropertiesDictionary { [TurnContext.Key] = """["old"]""", ["note"] = "keep" };
        answer.AdditionalProperties = original;
        var question = new ChatMessage(ChatRole.User, [answer, new TextContent("What is left?")]);

        TurnContext.Set(question, ["new"]);

        Assert.True(original.ContainsKey(TurnContext.Key));
        Assert.False(answer.AdditionalProperties!.ContainsKey(TurnContext.Key));
        Assert.Equal("keep", answer.AdditionalProperties["note"]);
        question.Contents.RemoveAt(0);
        Assert.True(TurnContext.TryGet(question, out var saved));
        Assert.Equal(["new"], saved);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------- a tool result saved together with other content ----------

    private static FunctionCallContent Call(string id) => new(id, "invoices", new Dictionary<string, object?> { ["who"] = id });

    private static FunctionResultContent Result(string id) => new(id, "result of " + id);

    public static TheoryData<string> Providers => ["openai", "claude", "gemini", "ollama"];

    /// <summary>Kinds of the parts of a request in their order: <c>text</c>, <c>call</c>, <c>result</c>.</summary>
    private static string Order(string provider, List<ChatMessage> history)
    {
        var options = new ChatOptions { ModelId = "gpt-6-luna", MaxOutputTokens = 100 };
        JsonNode body;
        switch (provider)
        {
            case "openai":
                body = ResponsesRequest.Build(history, options, ResponsesRequestTests.Settings, stream: false)["input"]!;
                break;
            case "claude":
                options.ModelId = "claude-haiku-5-5";
                body = AnthropicRequest.Build(history, options, new AnthropicSettings("anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
                    PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
                    TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)), stream: false, useFallback: false)["messages"]!;
                break;
            case "gemini":
                options.ModelId = "gemini-3.8-flash";
                body = GeminiRequest.Build(history, options, "vertex")["contents"]!;
                break;
            default:
                body = OllamaRequest.Build(history, options, "gemma4:26b", new OllamaSettings("local", new Uri("http://localhost:11434/"), null, null,
                    TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5)), stream: false)["messages"]!;
                break;
        }

        var parts = new List<string>();
        Read(body);
        return string.Join(" ", parts);

        void Read(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Read(item);
                    }

                    break;
                case JsonObject item when (string?)item["type"] is "function_call" or "tool_use" || item["functionCall"] is not null:
                    parts.Add("call");
                    break;
                case JsonObject item when (string?)item["type"] is "function_call_output" or "tool_result" || item["functionResponse"] is not null || (string?)item["role"] == "tool":
                    parts.Add("result");
                    break;
                case JsonObject item when item["tool_calls"] is JsonArray calls:
                    parts.AddRange(calls.Select(_ => "call"));
                    break;
                case JsonObject item when item["text"] is JsonValue || item["content"] is JsonValue:
                    parts.Add("text");
                    break;
                case JsonObject item:
                    Read(item["content"] ?? item["parts"]);
                    break;
            }
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public void Turn_saved_as_one_message_keeps_the_results_behind_their_calls(string provider) => Assert.Equal(
        "text call call result result text text",
        Order(provider,
        [
            new(ChatRole.User, "Whose invoices are late?"),
            new(ChatRole.Assistant, [Call("a"), Call("b"), Result("a"), Result("b"), new TextContent("Two of them.")]),
            new(ChatRole.User, "Which?"),
        ]));

    [Theory]
    [MemberData(nameof(Providers))]
    public void Result_and_text_of_the_user_in_one_message_are_sent_apart(string provider)
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Whose invoices are late?"),
            new(ChatRole.Assistant, [Call("a")]),
            new(ChatRole.User, [new TextContent("And add the amounts."), Result("a")]),
        ];

        Assert.Equal("text call result text", Order(provider, history));
        if (provider == "gemini")
        {
            Assert.Equal(4, GeminiRequest.Build(history, new() { ModelId = "gemini-3.8-flash" }, "vertex")["contents"]!.AsArray().Count);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public void Result_of_an_earlier_call_goes_before_the_text_of_the_answer(string provider) => Assert.Equal(
        "text call result text",
        Order(provider,
        [
            new(ChatRole.User, "Whose invoices are late?"),
            new(ChatRole.Assistant, [Call("a")]),
            new(ChatRole.Assistant, [new TextContent("Two of them."), Result("a")]),
        ]));

    [Fact]
    public void Contents_that_a_provider_cannot_attach_are_described()
    {
        var text = Ziarno.Providers.ZiarnoJson.ToolResultToString(new List<AIContent>
        {
            new TextContent("Files:"), new UriContent("https://example.com/a.pdf", "application/pdf"), new HostedFileContent("file-7"), new ErrorContent("no access"),
        });

        Assert.Contains("https://example.com/a.pdf", text, StringComparison.Ordinal);
        Assert.Contains("file-7", text, StringComparison.Ordinal);
        Assert.Contains("no access", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Extensions.AI", text, StringComparison.Ordinal);
    }

    // ---------- service tiers of OpenAI ----------

    [Theory]
    [InlineData("default", 1.0)]
    [InlineData("fast", 2.0)]
    [InlineData("priority", 2.0)]
    [InlineData("flex", 0.5)]
    public void Tier_that_handled_the_call_sets_its_price(string tier, double factor)
    {
        using var reply = JsonDocument.Parse($$$"""{"service_tier":"{{{tier}}}","usage":{"input_tokens":1000,"output_tokens":100,"total_tokens":1100}} """);
        var pricing = new ModelPricing { InputPerMillion = 2, OutputPerMillion = 10 };

        Assert.Equal(0.003m * (decimal)factor, pricing.Calculate(ResponsesParser.ReportedUsage(reply.RootElement)));
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", true)]
    [InlineData(null, true)]
    [InlineData("https://eu.api.openai.com/v1", false)]
    public void Regional_OpenAI_address_gets_no_global_price(string? endpoint, bool priced)
    {
        var options = new ZiarnoOptions
        {
            UseKnownPricing = true,
            Providers = { ["openai"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = endpoint } },
        };

        Assert.Equal(priced, ZiarnoCatalog.ResolvePricing(options, new() { Provider = "openai", Model = "gpt-6.1-sol" }, "gpt-6.1-sol") is not null);
    }

    // ---------- budget observers ----------

    private static BudgetRequest Request(decimal cost) => new(new("firm", "user"), "chat", "luna", cost, "USD");

    [Fact]
    public async Task Observer_of_a_tier_over_its_limit_may_call_a_model_and_is_not_told_about_its_own_call()
    {
        CompositeLlmBudget? budget = null;
        var calls = new List<Exception?>();
        budget = new CompositeLlmBudget([new BudgetTier("monitored", new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 0.01m)), BudgetTierMode.Monitor,
            onMonitorExceededAsync: async (_, ct) => calls.Add(await Record.ExceptionAsync(async () => await budget!.ReserveAsync(Request(1m), ct))))]);

        await budget.ReserveAsync(Request(1m), Ct);

        Assert.Null(Assert.Single(calls));
    }

    [Fact]
    public async Task Work_started_during_a_budget_operation_may_call_a_model_after_it_ended()
    {
        CompositeLlmBudget? budget = null;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? work = null;
        budget = new CompositeLlmBudget([new BudgetTier("mapped", new InMemoryLlmBudget(new BudgetLimits(TenantMonthly: 100m)),
            mapRequestAsync: (request, _) =>
            {
                work ??= Task.Run(async () =>
                {
                    await ended.Task;
                    await budget!.ReserveAsync(Request(1m), Ct);
                }, Ct);
                return ValueTask.FromResult<BudgetRequest?>(request);
            })]);

        await budget.ReserveAsync(Request(1m), Ct);
        ended.SetResult();

        await work!;
    }

    // ---------- an approval response with a new question ----------

    [Fact]
    public void Response_to_an_approval_with_a_new_question_is_a_question()
    {
        var request = new ToolApprovalRequestContent("r1", Call("a"));
        var onlyResponse = new ChatMessage(ChatRole.User, [request.CreateResponse(false)]);
        var question = new ChatMessage(ChatRole.User, [request.CreateResponse(false), new TextContent("Forget it. Show my invoices.")]);
        List<ChatMessage> history = [new(ChatRole.User, "Close all tickets"), new(ChatRole.Assistant, [request]), question];

        Assert.False(ChatTurns.IsUserTurn(onlyResponse));
        Assert.True(ChatTurns.IsUserTurn(question));
        Assert.Equal(2, ChatTurns.LastUserTurn(history));

        TurnContext.Set(question, ["Today is Thursday."]);
        var sent = TurnContext.Expand(history);

        Assert.Equal(5, sent.Count);
        Assert.IsType<ToolApprovalResponseContent>(Assert.Single(sent[2].Contents));
        Assert.Equal(("Today is Thursday.", "Forget it. Show my invoices."), (sent[3].Text, sent[4].Text));
        Assert.Equal(sent.Select(m => m.Text), TurnContext.Expand(sent).Select(m => m.Text));
        Assert.Equal(2, question.Contents.Count);   // the history of the application stays as it was

        // Removing a completed approval must leave the context with the original user message.
        question.Contents.RemoveAt(0);
        Assert.True(TurnContext.TryGet(question, out var kept));
        Assert.Equal(["Today is Thursday."], kept);

        // Replace the previous representation on the approval response as well.
        var older = new ChatMessage(ChatRole.User, [request.CreateResponse(false), new TextContent("Show my invoices.")]);
        older.Contents[0].AdditionalProperties = new() { [TurnContext.Key] = """["old"]""" };
        TurnContext.Set(older, ["new"]);
        Assert.True(TurnContext.TryGet(older, out var overwritten));
        Assert.Equal(["new"], overwritten);
    }
}

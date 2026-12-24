using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Extraction;
using Ziarno.OpenAI;
using Ziarno.Tools;

namespace Ziarno.LiveTests;

/// <summary>The behavior an application relies on, checked on a small real model of every provider.</summary>
public sealed class ProviderLiveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> All => LiveHost.All;

    public static TheoryData<string> Cloud => LiveHost.Cloud;

    [Theory, MemberData(nameof(All))]
    public async Task Text_answer_has_the_model_alias_and_a_usage_record(string alias)
    {
        LiveHost.Require(alias);
        var usage = new UsageLog();
        await using var services = LiveHost.Build(usage: usage);

        var response = await services.GetRequiredService<IZiarno>().Chat(alias).GetResponseAsync("What is the capital of Poland? Answer with one word.", cancellationToken: Ct);

        Assert.Contains("Warsaw", response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(alias, response.GetModelAlias());
        var record = Assert.Single(usage.Records);
        Assert.True(record.InputTokens > 0 && record.OutputTokens > 0);
        if (alias != "ollama")
        {
            Assert.True(response.GetCost() > 0);
        }

        LiveHost.Log($"{alias}: {record.ProviderModelId}, {record.InputTokens}/{record.OutputTokens} tokens, {response.GetCost()} USD");
    }

    [Theory, MemberData(nameof(All))]
    public async Task Streaming_gives_the_same_kind_of_answer_in_parts(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();
        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in services.GetRequiredService<IZiarno>().Chat(alias)
            .GetStreamingResponseAsync("Count from one to ten in words, separated by commas.", cancellationToken: Ct))
        {
            updates.Add(update);
        }

        Assert.True(updates.Count(u => u.Text.Length > 0) > 1);
        Assert.Contains("ten", updates.ToChatResponse().Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory, MemberData(nameof(All))]
    public async Task Structured_output_is_read_into_a_record(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();

        var response = await services.GetRequiredService<IZiarno>().Chat(alias).GetResponseAsync<Invoice>(
            "Read the invoice: number INV-2026-17, issued on 3 November 2026 by Example Ltd, total due 1,250.50 EUR.", cancellationToken: Ct);

        Assert.Equal(new Invoice("INV-2026-17", new DateOnly(2026, 11, 3), 1250.50m, "EUR"), response.Result);
    }

    /// <summary>A call that the tool loop withheld stays in the history without a result; no provider may refuse the next question because of it.</summary>
    [Theory, MemberData(nameof(All))]
    public async Task Conversation_goes_on_after_a_call_that_did_not_run(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();
        var chat = services.GetRequiredService<IZiarno>().Chat(alias);
        var cancel = AIFunctionFactory.Create((string order) => "cancelled", "cancel_order", "Cancels an order.").AsDeclarationOnly();
        List<ChatMessage> history = [new(ChatRole.User, "Cancel the order ACME-2041.")];

        var asked = await chat.GetResponseAsync(history, new ChatOptions { Tools = [cancel], ToolMode = ChatToolMode.RequireAny }, Ct);
        var call = Assert.Single(asked.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        call.InformationalOnly = true;   // as the loop does
        history.AddRange(asked.Messages);
        history.Add(new(ChatRole.User, "Is the order cancelled now? Answer only yes or no."));
        var answer = await chat.GetResponseAsync(history, new ChatOptions { Tools = [cancel], ToolMode = ChatToolMode.None }, Ct);

        LiveHost.Log($"{alias}: {answer.Text}");
        Assert.Contains("no", answer.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Dates written in words, read into <c>DateOnly</c> without any description. Without the hint that Ziarno adds (DateFormatHints), small
    /// models return years such as 3115: the provider forces the format, but nobody tells the model what the format is.
    /// </summary>
    [Theory, MemberData(nameof(All))]
    public async Task Dates_written_in_words_keep_their_year(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();
        var chat = services.GetRequiredService<IZiarno>().Chat(alias);
        (string Text, DateOnly Date)[] samples =
        [
            ("Read the invoice: number A-5512, issued on 7 May 2025 by Example Ltd, total due 18.20 USD.", new(2025, 5, 7)),
            ("Read the invoice: number INV-9, issued on 3 November 2026 by Example Ltd, total due 40 EUR.", new(2026, 11, 3)),
            ("Odczytaj fakturę: FV/8/2026 z 12 marca 2026 r., razem 120,00 zł.", new(2026, 3, 12)),
        ];

        foreach (var (text, date) in samples)
        {
            var response = await chat.GetResponseAsync<Invoice>(text, cancellationToken: Ct);
            Assert.Equal(date, response.Result.Issued);
        }
    }

    [Theory, MemberData(nameof(All))]
    public async Task Tool_loop_runs_the_tools_and_survives_a_serialized_history(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();
        var chat = services.GetRequiredService<IZiarno>().Chat(alias);
        var calls = 0;
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(([Description("Ticket number")] int number) => { calls++; return number == 17 ? "waiting for the customer" : "closed"; },
                "ticket_state", "Current state of a support ticket.")],
        };
        List<ChatMessage> history = [new(ChatRole.User, "What is the state of ticket 17?")];

        var first = await chat.GetResponseAsync(history, options, Ct);
        history.AddRange(first.Messages);
        Assert.Equal(1, calls);
        Assert.Contains("waiting", first.Text, StringComparison.OrdinalIgnoreCase);

        // The next turn continues from JSON, as in an application that keeps conversations in a database.
        history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        history.Add(new(ChatRole.User, "And ticket 18?"));
        var second = await chat.GetResponseAsync(history, options, Ct);

        Assert.Equal(2, calls);
        Assert.Contains("closed", second.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The generated schema of a type with <c>[JsonDerivedType]</c>: the provider accepts a field called <c>$type</c> and the model fills it in.</summary>
    [Theory]
    [InlineData("gpt", true), InlineData("gpt", false), InlineData("claude", true), InlineData("claude", false), InlineData("gemini", false), InlineData("ollama", false)]
    public async Task Derived_type_in_a_tool_argument_is_chosen_by_its_discriminator(string alias, bool strict)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();
        var home = new Home();
        var options = new ChatOptions { Tools = [.. home.ZiarnoTools()], AdditionalProperties = new() { [ZiarnoKeys.StrictTools] = strict } };

        var response = await services.GetRequiredService<IZiarno>().Chat(alias).GetResponseAsync("Heat the kitchen to 21 degrees.", options, Ct);

        LiveHost.Log($"{alias}, strict {strict}: {home.Last}, {response.GetCost()} USD; " + string.Join(" → ", response.Messages.SelectMany(m => m.Contents).Select(c => c switch
        {
            FunctionCallContent call => call.Name + JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions),
            FunctionResultContent result => result.Result?.ToString(),
            _ => (c as TextContent)?.Text,
        })));
        Assert.Equal(new HeatRoom("kitchen", 21), Assert.IsType<HeatRoom>(home.Last) with { Room = ((HeatRoom)home.Last).Room.ToLowerInvariant() });
    }

    [Theory, MemberData(nameof(All))]
    public async Task Derived_types_are_read_from_structured_output(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();

        var result = await services.GetRequiredService<IZiarno>().ExtractAsync<HomePlan>(
            [new(ChatRole.User, "Read the two commands: first heat the kitchen to 21 degrees, then dim the lights in the hall to 40 percent.")],
            _ => [], HomeJson.Default.Options, new() { Tasks = [alias] }, Ct);

        LiveHost.Log($"{alias}: {result.Value}, " + string.Join("; ", result.Attempts.Select(a => $"{a.Failure} {a.Error} {a.Cost} USD")));
        Assert.Equal(21, Assert.IsType<HeatRoom>(result.Value?.First).Celsius);
        Assert.Equal(40, Assert.IsType<DimLights>(result.Value?.Second).Percent);
    }

    /// <summary>
    /// The output limit cuts the response in the middle of the tool arguments. The tool would close every open ticket when called without
    /// a filter, so running a partly read call is the worst possible outcome. The turn must end with an error and the tool must not run.
    /// Gemini is left out: with these limits it spends the tokens on thinking and does not start the call at all.
    /// </summary>
    [Theory, InlineData("gpt"), InlineData("claude"), InlineData("ollama")]
    public async Task A_tool_call_cut_off_by_the_output_limit_never_runs(string alias)
    {
        LiveHost.Require(alias);
        var rounds = new RoundLog();
        await using var services = LiveHost.Build(configureServices: s => rounds.Attach(s, alias switch { "gpt" => "openai", "claude" => "anthropic", _ => alias }));
        var chat = services.GetRequiredService<IZiarno>().Chat(alias);
        var runsAfterCutOff = 0;
        var tool = AIFunctionFactory.Create(
            ([Description("Reason shown to the customers, at least five full sentences")] string? reason = null,
             [Description("Customer number; without it the tool closes the tickets of all customers")] string? customer = null) =>
            {
                runsAfterCutOff += rounds.LastWasCutOff ? 1 : 0;
                return "closed";
            },
            "close_tickets", "Closes open tickets. Without a filter it closes every open ticket.");
        var truncated = 0;
        foreach (var limit in (int[])[16, 20, 24, 28, 32, 40])
        {
            var options = new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.RequireSpecific("close_tickets"), MaxOutputTokens = limit, Reasoning = new() { Effort = ReasoningEffort.None } };
            try
            {
                var response = await chat.GetResponseAsync("Close the open tickets of customer C-1042. Write the full reason first.", options, Ct);
                LiveHost.Log($"{alias}, limit {limit}: {response.FinishReason}");
            }
            catch (LlmException ex) when (ex.Kind == LlmErrorKind.OutputTruncated)
            {
                truncated++;
                LiveHost.Log($"{alias}, limit {limit}: {ex.Kind}");
            }
        }

        Assert.Equal(0, runsAfterCutOff);
        Assert.True(truncated > 0, "No limit cut the call off, so this run proves nothing.");
    }

    /// <summary>The newer Claude models run the search in code, and the next question sends the blocks of that code back.</summary>
    [Fact]
    public async Task Claude_accepts_its_own_web_search_in_the_next_turn()
    {
        LiveHost.Require("claude");
        await using var host = LiveHost.Build(o =>
        {
            o.Models["search"] = new() { Provider = "anthropic", Model = "claude-sonnet-5-6", Reasoning = "low" };
            o.Tasks["search"] = new() { Model = "search" };
        });
        var chat = host.GetRequiredService<IZiarno>().Chat("search");
        var options = new ChatOptions { Tools = [new HostedWebSearchTool()], MaxOutputTokens = 4000 };
        List<ChatMessage> history = [new(ChatRole.User, "Search the web: what is the latest stable version of PostgreSQL? One sentence.")];

        var first = await chat.GetResponseAsync(history, options, Ct);
        history.AddRange(JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(first.Messages, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!);
        history.Add(new(ChatRole.User, "Repeat only its number."));
        var second = await chat.GetResponseAsync(history, options, Ct);

        LiveHost.Log($"{first.Text} | {second.Text}");
        Assert.Matches("[0-9]{2}", second.Text);
    }

    /// <summary>
    /// Claude calls the web search and a tool of the application in one step. The provider runs the search only after it has got the result of the
    /// tool, so the waiting search has to go back, and its result stands at the beginning of the next answer. Sonnet runs its searches in code.
    /// </summary>
    [Theory, InlineData("claude-haiku-5-5", false), InlineData("claude-sonnet-5-6", true)]
    public async Task Claude_runs_a_search_that_waited_for_a_tool_of_the_application(string model, bool streaming)
    {
        LiveHost.Require("claude");
        await using var host = LiveHost.Build(o =>
        {
            o.Models["search"] = new() { Provider = "anthropic", Model = model, Reasoning = "low" };
            o.Tasks["search"] = new() { Model = "search" };
        });
        var chat = host.GetRequiredService<IZiarno>().Chat("search");
        var stock = AIFunctionFactory.Create(() => "17 pieces", "read_stock", "Number of coffee grinders in our warehouse.");
        var options = new ChatOptions { Tools = [new HostedWebSearchTool(), stock], MaxOutputTokens = 5000 };
        List<ChatMessage> history = [new(ChatRole.User,
            "In your first step call two tools in parallel, in the same response and without any text: web_search (query: latest stable PostgreSQL version) and read_stock. "
            + "Then answer in one sentence with the version and the stock.")];

        var first = streaming
            ? await chat.GetStreamingResponseAsync(history, options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync(history, options, Ct);

        var answers = first.Messages.Where(m => m.Role == ChatRole.Assistant).ToList();
        LiveHost.Log(string.Join(" || ", answers.Select(m => string.Join(", ", Blocks(m).Select(b => (string?)b!["type"])))) + " => " + first.Text);
        var waiting = Blocks(answers[0]).Where(b => (string?)b!["type"] == "server_tool_use").Select(b => (string?)b!["id"])
            .Except(Blocks(answers[0]).Select(b => (string?)b!["tool_use_id"])).ToList();
        Assert.True(waiting.Count > 0, "The model did not call both tools in one step, so this run proves nothing.");
        Assert.All(waiting, id => Assert.Contains(Blocks(answers[1]), b => (string?)b!["tool_use_id"] == id));

        history.AddRange(JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(first.Messages, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!);
        history.Add(new(ChatRole.User, "Repeat only the stock number."));
        Assert.Contains("17", (await chat.GetResponseAsync(history, options, Ct)).Text, StringComparison.Ordinal);

        // An application that changed the message with the search keeps a conversation that Claude accepts. Its reasoning no longer fits, hence Recover.
        history[1].AdditionalProperties = null;
        options.AdditionalProperties = new() { [ZiarnoKeys.ThinkingPrefixMismatch] = "Recover" };
        Assert.Contains("17", (await chat.GetResponseAsync(history, options, Ct)).Text, StringComparison.Ordinal);

        static JsonArray Blocks(ChatMessage message) => JsonNode.Parse(message.AdditionalProperties!["ziarno.anthropic.content"]!.ToString()!)!.AsArray();
    }

    [Fact]
    public async Task Failover_moves_to_the_next_provider_when_the_first_one_does_not_respond()
    {
        LiveHost.Require("claude");
        var usage = new UsageLog();
        await using var services = LiveHost.Build(options =>
        {
            options.Providers["down"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = "http://127.0.0.1:9/v1", ApiKey = "unused" };
            options.Models["down"] = new() { Provider = "down", Model = "gpt-6-luna" };
            options.Tasks["with-fallback"] = new() { Model = "down", Fallback = ["claude"] };
            options.Retry.MaxRetries = 0;
        }, usage);
        var ai = services.GetRequiredService<IZiarno>();

        var response = await ai.Chat("with-fallback").GetResponseAsync("Reply with the single word ready.", cancellationToken: Ct);

        Assert.Contains("ready", response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("claude", response.GetModelAlias());
        Assert.Equal(["claude"], usage.Records.Select(r => r.Model));   // a refused connection is not a billed call, so only the answer is recorded
    }

    [Theory, MemberData(nameof(Cloud))]
    public async Task Counted_input_tokens_match_the_billed_ones(string alias)
    {
        LiveHost.Require(alias);
        await using var services = LiveHost.Build();
        var ai = services.GetRequiredService<IZiarno>();
        List<ChatMessage> messages = [new(ChatRole.User, "List three things to check before publishing a NuGet package. One short line each.")];
        var options = new ChatOptions { Instructions = "Answer briefly.", MaxOutputTokens = 300 };

        var counted = await ai.ModelTokens(alias).CountAsync(messages, options, Ct);
        var estimated = ai.ModelTokens(alias).Estimate(messages, options);
        var response = await ai.Chat(alias).GetResponseAsync(messages, options, Ct);

        LiveHost.Log($"{alias}: counted {counted.Tokens} ({counted.Method}), estimated {estimated.Tokens}, billed {response.Usage?.InputTokenCount}");
        Assert.True(counted.Exact);
        Assert.InRange(response.Usage?.InputTokenCount ?? 0, counted.Tokens - 12, counted.Tokens + 12);
        Assert.InRange(estimated.Tokens, counted.Tokens * 0.5, counted.Tokens * 1.6);
    }

    /// <summary>Notes whether the provider itself reported the last response as cut off, independently of what Ziarno makes of it.</summary>
    private sealed class RoundLog
    {
        public bool LastWasCutOff { get; private set; }

        public void Attach(IServiceCollection services, string provider) =>
            services.AddHttpClient($"ziarno-{provider}").AddHttpMessageHandler(() => new Handler(this));

        private sealed class Handler(RoundLog log) : DelegatingHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = await base.SendAsync(request, cancellationToken);
                await response.Content.LoadIntoBufferAsync(cancellationToken);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                log.LastWasCutOff = body.RootElement.TryGetProperty("done_reason", out var done) ? done.GetString() == "length"
                    : body.RootElement.TryGetProperty("stop_reason", out var stop)
                    ? stop.GetString() == "max_tokens"
                    : body.RootElement.TryGetProperty("status", out var status) && status.GetString() == "incomplete";
                return response;
            }
        }
    }

    internal sealed record Invoice(string Number, DateOnly Issued, decimal Total, string Currency);
}

public sealed record HomePlan(HomeCommand First, HomeCommand Second);

[JsonDerivedType(typeof(HeatRoom), "heat")]
[JsonDerivedType(typeof(DimLights), "dim")]
public abstract record HomeCommand;

public sealed record HeatRoom(string Room, int Celsius) : HomeCommand;

public sealed record DimLights(string Room, int Percent) : HomeCommand;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(HomeCommand))]
[JsonSerializable(typeof(HomePlan))]
[JsonSerializable(typeof(string))]
public sealed partial class HomeJson : JsonSerializerContext;

[ZiarnoToolJson(typeof(HomeJson))]
public sealed partial class Home
{
    public HomeCommand? Last { get; private set; }

    [ZiarnoTool("run_command"), Description("Runs one command in the house.")]
    public string Run([Description("The command to run.")] HomeCommand command)
    {
        Last = command;
        return "Done.";
    }
}

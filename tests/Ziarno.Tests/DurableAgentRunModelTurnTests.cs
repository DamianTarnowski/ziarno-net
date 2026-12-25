#pragma warning disable ZIARNO033
#pragma warning disable ZIARNO026
#pragma warning disable ZIARNO013
#pragma warning disable ZIARNO022
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Ziarno.Agents;
using Ziarno.Audit;
using Ziarno.OpenAI;
using Ziarno.Testing;
using Ziarno.Tools;
using Ziarno.Tools.Execution;
using static Ziarno.Tests.DurableAgentRunSafetyTests;

namespace Ziarno.Tests;

/// <summary>
/// One step of a durable run seen from outside: calls the client has already run, the cost of a turn without an answer, a cancellation and
/// the deadline. Model responses are recordings served by a local server; the clients around them only pass them on in another shape.
/// </summary>
public sealed class DurableAgentRunModelTurnTests
{
    [Theory]
    [InlineData("USD", false)]
    [InlineData("USD", true)]
    [InlineData("PLN", false)]
    [InlineData(null, false)]
    public async Task An_embedding_in_the_clients_loop_counts_towards_the_same_cost_limit(string? currency, bool alreadyCombined)
    {
        await using var text = new FaultyProvider(Recorded(OpenAIAnswer));
        await using var vectors = new FaultyProvider(FaultyReply.Body(EmbeddingUsageFixture.Response().ToJsonString()));
        using var host = OpenAIHost(text, "USD");
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["capture"] = new() { Type = "OpenAI", Endpoint = vectors.Url + "v1", ApiKey = "offline-fixture" };
            o.Embeddings["default"] = new()
            {
                Provider = "capture", Model = "text-embedding-3-large", Dimensions = 1024,
                Pricing = currency is null ? null : new() { Currency = currency, InputPerMillion = 1m },
            };
        }).AddOpenAI();
        using var embeddingHost = services.BuildServiceProvider();
        using var usage = UsageScope.Begin();
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            _ = await embeddingHost.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(EmbeddingUsageFixture.Inputs(), cancellationToken: Ct);
            var last = await ask(history);
            if (alreadyCombined) last.AdditionalProperties![ZiarnoKeys.Cost] = usage.TotalCost;
            return last;
        });

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore()).StartOrResumeAsync(Budgeted("10"), Ct)).Run;

        Assert.Equal((1, 1), (vectors.Requests.Count, text.Requests.Count));
        Assert.Equal(2, usage.Records.Count);
        Assert.Equal(Assert.Single(usage.Records, r => r.Operation == "chat").InputTokens, run.TotalInputTokens);
        if (currency == "USD")
        {
            Assert.Equal(AgentRunStatus.Completed, run.Status);
            Assert.Equal(usage.TotalCost, run.TotalCost);
            Assert.Equal(usage.TotalCost, run.Steps[^1].StepCost);
        }
        else
        {
            Assert.Equal((AgentRunStatus.LimitExceeded, AgentRunLimitReason.UnknownStepCost), (run.Status, run.LimitReason));
            Assert.Null(run.Steps[^1].StepCost);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_turn_cost_matches_the_tokens_of_all_calls_in_the_clients_loop(bool combined, bool capped)
    {
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        decimal expected = 0;
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var first = await ask(history);
            var call = Assert.Single(Calls(first));
            var result = Result(call.CallId);
            var last = await ask([.. history, .. first.Messages, result]);
            expected = first.GetCost()!.Value + last.GetCost()!.Value;
            if (combined) last.AdditionalProperties![ZiarnoKeys.Cost] = expected;
            return Joined(last, [.. first.Messages, result, .. last.Messages], last.FinishReason);
        });
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        using var usage = UsageScope.Begin();

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore(), toolbox)
            .StartOrResumeAsync(capped ? Budgeted("0.000001") : Request(), Ct)).Run;

        Assert.Equal(0, writes);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(2, usage.Records.Count(r => r.Operation == "chat" && r.Success));
        Assert.Equal(usage.Records.Sum(r => r.InputTokens), run.TotalInputTokens);
        Assert.Equal(usage.Records.Sum(r => r.OutputTokens), run.TotalOutputTokens);
        Assert.True(expected > 0);
        Assert.Equal(expected, run.TotalCost);
        Assert.Equal(expected, run.Steps[^1].StepCost);
        Assert.Equal(capped ? AgentRunStatus.LimitExceeded : AgentRunStatus.Completed, run.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("PLN")]
    public async Task A_last_price_does_not_replace_an_unknown_or_mixed_turn_total(string? currency)
    {
        await using var first = new FaultyProvider(Recorded(OpenAIAnswer));
        await using var last = new FaultyProvider(Recorded(OpenAIAnswer));
        using var before = OpenAIHost(first, currency);
        using var after = OpenAIHost(last, "USD");
        var client = new LoopClient(Client(after).Chat("default"), async (history, ask) =>
        {
            var prior = await Client(before).Chat("default").GetResponseAsync(history, cancellationToken: Ct);
            return await ask([.. history, .. prior.Messages, new ChatMessage(ChatRole.User, "Continue.")]);
        });

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore()).StartOrResumeAsync(Budgeted("10"), Ct)).Run;

        Assert.Equal((1, 1), (first.Connections, last.Connections));
        Assert.Equal(AgentRunStatus.LimitExceeded, run.Status);
        Assert.Equal(AgentRunLimitReason.UnknownStepCost, run.LimitReason);
        Assert.Null(run.Steps[^1].StepCost);
        Assert.True(run.TotalInputTokens > 0);
    }

    private const string OpenAIAnswer = "responses-commentary-json.json";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------- calls run by the client ----------

    /// <summary>A client with its own tool loop returns the call, its result and the answer; the loop of MEAI marks such a call as informational.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Call_already_run_by_the_client_is_saved_and_not_run_again(bool informational, bool cutOffAnswer)
    {
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var first = await ask(history);
            var call = Assert.Single(Calls(first));
            var result = Result(call.CallId);
            var last = await ask([.. history, .. first.Messages, result]);
            call.InformationalOnly = informational;
            return Joined(last, [.. first.Messages, result, .. last.Messages], cutOffAnswer ? ChatFinishReason.Length : last.FinishReason);
        });

        var (run, writes) = await RunAsync(client);

        Assert.Equal((AgentRunStatus.Completed, 0), (run.Status, writes));
        Assert.Equal(cutOffAnswer ? nameof(LlmErrorKind.OutputTruncated) : null, run.ErrorCode);
        Assert.Equal(["user", "assistant", "tool", "assistant"], run.Messages.Select(m => m.Role));
        Assert.Equal(Assert.Single(run.Messages[1].ToolCalls!).CallId, Assert.Single(run.Messages[2].ToolResults!).CallId);
    }

    /// <summary>An answer cut off by the output limit ends the run, but the application can tell it from a full one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_answer_cut_off_by_the_output_limit_is_marked(bool cutOff)
    {
        await using var provider = new FaultyProvider(cutOff ? Changed(FinalText, root => root["stop_reason"] = "max_tokens") : Recorded(FinalText));
        using var host = Host(provider);

        var run = (await new DurableAgentRunner(Client(host), new InMemoryAgentRunStore()).StartOrResumeAsync(Request(), Ct)).Run;

        Assert.Equal((AgentRunStatus.Completed, cutOff ? nameof(LlmErrorKind.OutputTruncated) : null), (run.Status, run.ErrorCode));
        Assert.False(string.IsNullOrWhiteSpace(run.FinalText));
        Assert.Equal(cutOff, run.Steps[^1].Summary!.Contains("truncated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Loop_of_the_MEAI_client_leaves_a_call_with_its_result_in_the_history()
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var chat = Client(host).Chat("default");
        var write = WriteFunction(() => writes++);
        var declared = new ChatOptions { Tools = [write.AsDeclarationOnly()] };
        using var client = new FunctionInvokingChatClient(new LoopClient(chat, (history, _) => chat.GetResponseAsync(history, declared, Ct))) { AdditionalTools = [write] };

        var result = await new DurableAgentRunner(client, new InMemoryAgentRunStore()).StartOrResumeAsync(Request(), Ct);

        Assert.Equal((AgentRunStatus.Completed, 1), (result.Run.Status, writes));
        Assert.Equal(["user", "assistant", "tool", "assistant"], result.Run.Messages.Select(m => m.Role));
        Assert.Equal(Assert.Single(result.Run.Messages[1].ToolCalls!).CallId, Assert.Single(result.Run.Messages[2].ToolResults!).CallId);
    }

    /// <summary>A model that calls a tool although the application forbade calls: the run ends with the answer and the tool does not run.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_despite_ToolMode_None_does_not_run(bool ownClient)
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request() with { ChatOptions = new ChatOptions { ToolMode = ChatToolMode.None } };
        IChatClient client = Client(host).Chat("default");
        if (ownClient)
        {
            // A client without the round layer of Ziarno does not mark the calls.
            client = new LoopClient(client, async (history, ask) =>
            {
                var response = await ask(history);
                Calls(response).ForEach(call => call.InformationalOnly = false);
                return response;
            });
        }

        var result = await new DurableAgentRunner(client, new InMemoryAgentRunStore(), new Toolbox().Write(WriteFunction(() => writes++), trusted: true))
            .StartOrResumeAsync(request, Ct);

        Assert.Equal((AgentRunStatus.Completed, 0), (result.Run.Status, writes));
        Assert.Empty(result.Run.PendingToolCalls);
        Assert.Single(provider.Bodies);
    }

    [Fact]
    public async Task Call_does_not_run_when_the_client_removes_ToolMode_None_from_the_options()
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        using var client = new OptionsEditor(Client(host).Chat("default"), options => options.ToolMode = ChatToolMode.Auto);

        var result = await new DurableAgentRunner(client, new InMemoryAgentRunStore(), new Toolbox().Write(WriteFunction(() => writes++), trusted: true))
            .StartOrResumeAsync(Request() with { ChatOptions = new ChatOptions { ToolMode = ChatToolMode.None } }, Ct);

        Assert.Equal((AgentRunStatus.Completed, 0), (result.Run.Status, writes));
        Assert.Empty(result.Run.PendingToolCalls);
    }

    // ---------- a required function ----------

    private static AgentRunRequest Requiring(string function) => Request() with { ChatOptions = new ChatOptions { ToolMode = ChatToolMode.RequireSpecific(function) } };

    private static FaultyReply RequiredCall() => Changed(WriteCall, root => Named(root["content"]![0]!, "toolu_required", ReadTool, new() { ["letter"] = "a" }));

    private static void Named(System.Text.Json.Nodes.JsonNode call, string id, string tool, System.Text.Json.Nodes.JsonObject arguments)
    {
        call["id"] = id;
        call["name"] = tool;
        call["input"] = arguments;
    }

    private static AIFunction ReadFunction(Action onCall) => AIFunctionFactory.Create((string letter) => { onCall(); return "opened " + letter; }, ReadTool);

    /// <summary>Some models call another function than the required one. The run tells the model which one it has to call and goes on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_of_another_function_than_the_required_one_does_not_run(bool clientChangesOptions)
    {
        int reads = 0, writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        IChatClient client = Client(host).Chat("default");
        if (clientChangesOptions)
        {
            client = new OptionsEditor(client, options => options.ToolMode = ChatToolMode.Auto);
        }

        var result = await new DurableAgentRunner(client, new InMemoryAgentRunStore(),
            new Toolbox().Read(ReadFunction(() => reads++), trusted: true).Write(WriteFunction(() => writes++), trusted: true)).StartOrResumeAsync(Requiring(ReadTool), Ct);

        Assert.Equal((AgentRunStatus.Completed, 0, 0), (result.Run.Status, reads, writes));
        Assert.Equal(["user", "assistant", "tool", "assistant"], result.Run.Messages.Select(m => m.Role));
        var refusal = Assert.Single(result.Run.Messages[2].ToolResults!);
        Assert.Equal((Assert.Single(result.Run.Messages[1].ToolCalls!).CallId, ToolLoopChatClient.RequiredFunctionNotice(ReadTool), true),
            (refusal.CallId, refusal.ResultText, refusal.IsError));
        Assert.Equal(2, provider.Bodies.Count);
    }

    [Fact]
    public async Task Required_function_runs_and_another_one_next_to_it_does_not()
    {
        int reads = 0, writes = 0;
        await using var provider = new FaultyProvider(
            Changed(WriteCall, root =>
            {
                var content = root["content"]!.AsArray();
                content.Add(content[0]!.DeepClone());
                Named(content[1]!, "toolu_required", ReadTool, new() { ["letter"] = "a" });
            }), Recorded(FinalText));
        using var host = Host(provider);

        var result = await new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(),
            new Toolbox().Read(ReadFunction(() => reads++), trusted: true).Write(WriteFunction(() => writes++), trusted: true)).StartOrResumeAsync(Requiring(ReadTool), Ct);

        Assert.Equal((AgentRunStatus.Completed, 1, 0), (result.Run.Status, reads, writes));
        Assert.Equal(2, result.Run.Messages.Sum(m => m.ToolResults?.Count ?? 0));
    }

    /// <summary>The request of every step names the same function, but once the run has called it, the model may use the others.</summary>
    [Fact]
    public async Task Another_function_runs_after_the_required_one()
    {
        int reads = 0, writes = 0;
        await using var provider = new FaultyProvider(RequiredCall(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);

        var result = await new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(),
            new Toolbox().Read(ReadFunction(() => reads++), trusted: true).Write(WriteFunction(() => writes++), trusted: true)).StartOrResumeAsync(Requiring(ReadTool), Ct);

        Assert.Equal((AgentRunStatus.Completed, 1, 1), (result.Run.Status, reads, writes));
        Assert.Equal(["tool", null, null], provider.Bodies.Select(ToolChoice));
    }

    /// <summary>As in a tool loop, the provider is told to call a function only until the run has a call; otherwise it could never answer.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_is_not_made_to_call_a_function_again(bool anyFunction)
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var tool = WriteFunction(() => writes++);
        var request = Request() with { ChatOptions = new ChatOptions { ToolMode = anyFunction ? ChatToolMode.RequireAny : ChatToolMode.RequireSpecific(tool.Name) } };

        var result = await new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), new Toolbox().Write(tool, trusted: true)).StartOrResumeAsync(request, Ct);

        Assert.Equal((AgentRunStatus.Completed, 1), (result.Run.Status, writes));
        Assert.Equal([anyFunction ? "any" : "tool", null], provider.Bodies.Select(ToolChoice));
    }

    /// <summary>What the request forces; null for "auto", also when it is not named.</summary>
    private static string? ToolChoice(string body) =>
        (string?)System.Text.Json.Nodes.JsonNode.Parse(body)!["tool_choice"]?["type"] is { } type and not "auto" ? type : null;

    /// <summary>A client can return a sequence that gives its elements only once.</summary>
    [Fact]
    public async Task Arguments_of_a_pending_call_are_read_once()
    {
        List<int[]> received = [];
        var ids = new Queue<int>([7]);
        IEnumerable<int> Drain()
        {
            while (ids.TryDequeue(out var id))
            {
                yield return id;
            }
        }

        var replace = AIFunctionFactory.Create((string pozycja, string ilosc, int[] uzasadnienie) => { received.Add(uzasadnienie); return "replaced"; }, WriteTool);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            Calls(response).ForEach(call => call.Arguments!["uzasadnienie"] = Drain());
            return response;
        });

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore(), new Toolbox().Write(replace, trusted: true)).StartOrResumeAsync(Request(), Ct)).Run;

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal([7], Assert.Single(received));
        Assert.Contains("[7]", Assert.Single(run.Messages[1].ToolCalls!).ArgumentsJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_does_not_wait_for_the_approval_of_a_call_without_a_required_argument(bool complete)
    {
        var writes = 0;
        await using var provider = new FaultyProvider(
            complete ? Recorded(WriteCall) : Changed(WriteCall, root => root["content"]![0]!["input"]!.AsObject().Remove("ilosc")), Recorded(FinalText));
        using var host = Host(provider);

        var result = await new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), new Toolbox().Write(WriteFunction(() => writes++), trusted: true))
            .StartOrResumeAsync(Request(ToolWriteMode.Suggest), Ct);

        Assert.Equal((complete ? AgentRunStatus.WaitingForApproval : AgentRunStatus.Completed, 0), (result.Run.Status, writes));
        if (!complete)
        {
            Assert.Contains("ilosc", Assert.Single(result.Run.Messages[2].ToolResults!).ResultText, StringComparison.Ordinal);
        }
    }

    private sealed class OptionsEditor(IChatClient inner, Action<ChatOptions> edit) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            edit(options!);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }

    /// <summary>The text that decides whether the result counts as untrusted data must be the one that goes into the history.</summary>
    [Fact]
    public async Task Result_of_a_call_run_by_the_client_is_turned_into_text_once()
    {
        var text = new CountedText();
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var first = await ask(history);
            var call = Assert.Single(Calls(first));
            var last = await ask([.. history, .. first.Messages, Result(call.CallId)]);
            return Joined(last, [.. first.Messages, new(ChatRole.Tool, [new FunctionResultContent(call.CallId, text)]), .. last.Messages], last.FinishReason);
        });

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore(), new Toolbox().Write(WriteFunction(() => { }), trusted: false)).StartOrResumeAsync(Request(), Ct)).Run;

        Assert.Equal("read 1", Assert.Single(run.Messages[2].ToolResults!).ResultText);
        Assert.Equal(1, text.Reads);
    }

    private sealed class CountedText
    {
        public int Reads { get; private set; }

        public override string ToString() => $"read {++Reads}";
    }

    /// <summary>Everything in one assistant message is split in the history, because a provider reads tool results only from their own message.</summary>
    [Fact]
    public async Task Call_and_result_in_one_message_are_saved_as_separate_messages()
    {
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var first = await ask(history);
            var call = Assert.Single(Calls(first));
            var last = await ask([.. history, .. first.Messages, Result(call.CallId)]);
            return Joined(last, [new ChatMessage(ChatRole.Assistant, [call, .. Result(call.CallId).Contents, new TextContent(last.Text)])], last.FinishReason);
        });

        var (run, writes) = await RunAsync(client);

        Assert.Equal((AgentRunStatus.Completed, 0, "106838"), (run.Status, writes, run.FinalText));
        Assert.Equal(["user", "assistant", "tool", "assistant"], run.Messages.Select(m => m.Role));
    }

    [Fact]
    public async Task Unresolved_call_next_to_a_finished_one_runs_once()
    {
        await using var provider = new FaultyProvider(TwoCalls("toolu_first", "toolu_second"), Recorded(FinalText));
        using var host = Host(provider);
        var first = true;
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            return Interlocked.Exchange(ref first, false)
                ? Joined(response, [.. response.Messages, Result("toolu_first")], response.FinishReason)
                : response;
        });

        var (run, writes) = await RunAsync(client);

        Assert.Equal((AgentRunStatus.Completed, 1), (run.Status, writes));
        Assert.Equal(["toolu_first", "toolu_second"], run.Messages.SelectMany(m => m.ToolResults ?? []).Select(r => r.CallId));
        Assert.Equal("toolu_second", Assert.Single(run.Steps, s => s.Kind == AgentRunStepKind.ToolCall).CallId);
    }

    /// <summary>Some servers number the calls from the beginning, so the next turn of the client's loop repeats the identifier.</summary>
    [Fact]
    public async Task Same_identifier_in_a_later_turn_of_the_client_is_another_call()
    {
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var first = true;
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            if (!Interlocked.Exchange(ref first, false))
            {
                return response;
            }

            var result = Result(Assert.Single(Calls(response)).CallId);
            var next = await ask([.. history, .. response.Messages, result]);
            return Joined(next, [.. response.Messages, result, .. next.Messages], next.FinishReason);
        });

        var (run, writes) = await RunAsync(client);

        Assert.Equal((AgentRunStatus.Completed, 1), (run.Status, writes));
        Assert.Equal(["user", "assistant", "tool", "assistant", "tool", "assistant"], run.Messages.Select(m => m.Role));
    }

    /// <summary>Which call has run cannot be told, so nothing runs.</summary>
    [Theory]
    [InlineData("toolu_a", "toolu_b", "toolu_c", false)]   // a result of a call that is not there
    [InlineData("toolu_a", "toolu_b", "", false)]          // a result without an identifier
    [InlineData("toolu_a", "toolu_a", "toolu_a", false)]   // one result for two calls with the same identifier
    [InlineData("toolu_a", "toolu_b", "toolu_a", true)]    // the conversation went on with a call left open
    public async Task Results_that_cannot_be_matched_with_their_calls_are_refused(string call1, string call2, string result, bool goesOn)
    {
        await using var provider = new FaultyProvider(TwoCalls(call1, call2));
        using var host = Host(provider);
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            return Joined(response,
                [.. response.Messages, Result(result), .. goesOn ? [new ChatMessage(ChatRole.Assistant, "Next")] : Array.Empty<ChatMessage>()], response.FinishReason);
        });

        var (run, writes) = await RunAsync(client);

        Assert.Equal((AgentRunStatus.Failed, "InvalidTurnState", 0), (run.Status, run.ErrorCode, writes));
        Assert.True(run.TotalCost > 0m);
        Assert.Equal(1, provider.Connections);
    }

    /// <summary>The client read external data with a tool the Toolbox does not trust, so a later automatic write is held.</summary>
    [Fact]
    public async Task Result_of_a_tool_run_by_the_client_counts_as_untrusted_data()
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(ReadCall), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var first = true;
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            if (!Interlocked.Exchange(ref first, false))
            {
                return response;
            }

            var result = Result(Assert.Single(Calls(response)).CallId);
            var next = await ask([.. history, .. response.Messages, result]);
            return Joined(next, [.. response.Messages, result, .. next.Messages], next.FinishReason);
        });
        var toolbox = new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }.Write(WriteFunction(() => writes++), trusted: true);

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore(), toolbox).StartOrResumeAsync(Request(), Ct)).Run;

        Assert.Equal((AgentRunStatus.Completed, 0, true), (run.Status, writes, run.HasUntrustedToolData));
    }

    /// <summary>The identifier of a trusted read that the client ran comes back in a write that has not run yet and has no result.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Result_counts_as_untrusted_by_its_own_call_and_not_by_a_repeated_identifier(bool trustedRead, int expected)
    {
        var writes = 0;
        static FaultyReply SameId(string name) => Changed(name, static root => root["content"]!.AsArray()[^1]!["id"] = "call_0");
        await using var provider = new FaultyProvider(SameId(ReadCall), SameId(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var first = true;
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            if (!Interlocked.Exchange(ref first, false))
            {
                return response;
            }

            var next = await ask([.. history, .. response.Messages, Result("call_0")]);
            return Joined(next, [.. response.Messages, Result("call_0"), .. next.Messages], next.FinishReason);
        });
        var toolbox = new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }
            .Read(AIFunctionFactory.Create((string litera) => litera, ReadTool), trusted: trustedRead).Write(WriteFunction(() => writes++));

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore(), toolbox).StartOrResumeAsync(Request(), Ct)).Run;

        Assert.Equal((AgentRunStatus.Completed, expected), (run.Status, writes));
    }

    // ---------- calls refused before the tool ----------

    /// <summary>The worker crashes before it saves the refusal. The tool was never entered, so nothing about the call is uncertain.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_refused_before_the_tool_leaves_no_start_marker(bool checkFails)
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var write = checkFails
            ? new UnreadableSchemaOnce(WriteFunction(() => writes++))
            : AIFunctionFactory.Create((string pozycja, string ilosc, string powod = "") => { writes++; return pozycja + ilosc + powod; }, WriteTool);
        var client = new SlowClient(Client(host).Chat("default"), () => (write as UnreadableSchemaOnce)?.Arm());
        var toolbox = new Toolbox().Write(write, trusted: true);

        await Assert.ThrowsAsync<IOException>(() => new DurableAgentRunner(
            client, new DurableAgentRunRecoveryTests.CrashOnceOnToolCheckpointStore(store), toolbox).StartOrResumeAsync(Request(), Ct));
        Assert.Null(Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct)).ActiveToolCall);

        (write as UnreadableSchemaOnce)?.Arm();
        var done = await new DurableAgentRunner(client, store, toolbox).StartOrResumeAsync(Request(), Ct);

        Assert.Equal((AgentRunStatus.Completed, 0), (done.Run.Status, writes));
        Assert.True(Assert.Single(done.Run.Messages, m => m.ToolResults is not null).ToolResults![0].IsError);
    }

    // ---------- the cost of a turn without an answer ----------

    /// <summary>The recorded response with the status changed to <c>failed</c>: a transient error of a generation that was charged for.</summary>
    [Theory]
    [InlineData("PLN", "10", AgentRunLimitReason.CurrencyMismatch, "currency_mismatch")]
    [InlineData(null, "10", AgentRunLimitReason.UnknownStepCost, "unknown_step_cost")]
    [InlineData("USD", "0.000001", AgentRunLimitReason.MaxTotalCost, "max_total_cost")]
    public async Task Failed_turn_that_was_charged_for_goes_through_the_cost_limits(string? currency, string max, AgentRunLimitReason reason, string code)
    {
        await using var provider = new FaultyProvider(FailedAnswer(), Recorded(OpenAIAnswer));
        using var host = OpenAIHost(provider, currency);
        var store = new InMemoryAgentRunStore();
        var request = Budgeted(max);

        var stopped = await new DurableAgentRunner(Client(host), store).StartOrResumeAsync(request, Ct);

        Assert.Equal((AgentRunStatus.LimitExceeded, reason, code), (stopped.Run.Status, stopped.Run.LimitReason, stopped.Run.ErrorCode));
        Assert.Equal(currency == "USD", stopped.Run.TotalCost > 0m);
        Assert.True(stopped.Run.TotalInputTokens > 0);
        Assert.Equal(currency is not null, stopped.Run.Steps[^1].StepCost > 0m);
        Assert.False((await new DurableAgentRunner(Client(host), store).StartOrResumeAsync(request, Ct)).ExecutedAnyStep);
        Assert.Equal(1, provider.Connections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_turn_within_the_limits_or_free_of_charge_waits_to_be_resumed(bool rejected)
    {
        // A rejected request costs nothing, also when the price of the model is not known.
        await using var provider = new FaultyProvider(rejected ? FaultyReply.ServerError() : FailedAnswer());
        using var host = OpenAIHost(provider, rejected ? null : "USD");
        var store = new InMemoryAgentRunStore();

        await Assert.ThrowsAsync<LlmException>(() => new DurableAgentRunner(Client(host), store).StartOrResumeAsync(Budgeted("10"), Ct));

        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((AgentRunStatus.Running, !rejected), (run.Status, run.TotalCost > 0m));
    }

    [Fact]
    public async Task Successful_retry_counts_the_tokens_of_the_charged_attempt_too()
    {
        await using var provider = new FaultyProvider(FailedAnswer(), Recorded(OpenAIAnswer));
        using var host = OpenAIHost(provider, "USD", retries: 1);

        var run = (await new DurableAgentRunner(Client(host), new InMemoryAgentRunStore()).StartOrResumeAsync(Budgeted("10"), Ct)).Run;

        var usage = System.Text.Json.Nodes.JsonNode.Parse(Fixture(OpenAIAnswer))!["usage"]!;
        var expected = (2 * (long)usage["input_tokens"]!, 2 * (long)usage["output_tokens"]!);
        Assert.Equal((2, AgentRunStatus.Completed), (provider.Requests.Count, run.Status));
        Assert.Equal(expected, (run.TotalInputTokens, run.TotalOutputTokens));
        Assert.Equal(expected, (run.Steps[^1].InputTokens!.Value, run.Steps[^1].OutputTokens!.Value));
    }

    [Fact]
    public async Task Error_of_the_client_after_a_paid_call_keeps_the_cost()
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var store = new InMemoryAgentRunStore();
        var client = new SlowClient(Client(host).Chat("default"), static () => throw new InvalidOperationException("client"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DurableAgentRunner(client, store).StartOrResumeAsync(Request(), Ct));

        Assert.Equal("client", error.Message);
        await AssertPaidAndReadyAsync(store);
    }

    [Fact]
    public async Task Pause_by_the_AI_switch_after_a_paid_call_keeps_the_cost()
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var store = new InMemoryAgentRunStore();
        var client = new SlowClient(Client(host).Chat("default"), static () => throw new LlmException(LlmErrorKind.Unavailable, "paused") { IsAiSwitchPaused = true });

        var result = await new DurableAgentRunner(client, store).StartOrResumeAsync(Request(), Ct);

        Assert.True(result.AiSwitchPaused);
        Assert.True(result.Run.TotalCost > 0m);
        await AssertPaidAndReadyAsync(store);
    }

    // ---------- cancellation by the caller ----------

    [Theory]
    [InlineData("10", AgentRunStatus.Running)]
    [InlineData("0.000000001", AgentRunStatus.LimitExceeded)]
    public async Task Cancellation_by_the_caller_keeps_the_cost_of_the_interrupted_call(string max, AgentRunStatus expected)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider);
        var store = new InMemoryAgentRunStore();

        var running = new DurableAgentRunner(Client(host), new TokenHonouringStore(store)).StartOrResumeAsync(Budgeted(max), stop.Token);
        await provider.WaitForRequestsAsync(1, Wait, Ct);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));

        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((expected, null), (run.Status, run.LeaseOwner));
        Assert.True(run.TotalCost > 0m);
        Assert.True(run.TotalInputTokens > 0);
    }

    /// <summary>The answer arrives together with the cancellation: it is paid for, so the next worker finds it in the store.</summary>
    [Fact]
    public async Task Answer_that_arrives_after_the_cancellation_is_saved()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var store = new InMemoryAgentRunStore();
        var client = new SlowClient(Client(host).Chat("default"), stop.Cancel);
        var writes = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DurableAgentRunner(client, new TokenHonouringStore(store), new Toolbox().Write(WriteFunction(() => writes++), trusted: true)).StartOrResumeAsync(Request(), stop.Token));

        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((AgentRunStatus.Running, null), (run.Status, run.LeaseOwner));
        Assert.Single(run.PendingToolCalls);
        Assert.True(run.TotalCost > 0m);
        Assert.Equal((0, 1), (writes, provider.Requests.Count));
    }

    /// <summary>The caller has cancelled and the database fails once: the paid answer is still saved on the second attempt.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Answer_is_saved_again_after_an_error_of_the_store_also_after_the_cancellation(bool savedBeforeTheError)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore();
        var store = new FirstSaveStore(inner, async save =>
        {
            if (savedBeforeTheError) await save();
            throw new IOException("The connection to the database broke.");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DurableAgentRunner(new SlowClient(Client(host).Chat("default"), stop.Cancel), store,
            new Toolbox().Write(WriteFunction(static () => { }), trusted: true)).StartOrResumeAsync(Request(), stop.Token));

        await AssertPaidAndReadyAsync(inner);
        Assert.Equal((2, 1), (store.Saves, Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct)).PendingToolCalls.Count));
    }

    /// <summary>Both attempts share the time for saving: a store that fails late and then hangs does not hold the caller for twice as long.</summary>
    [Fact]
    public async Task Second_attempt_to_save_does_not_get_new_time_after_the_cancellation()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var store = new FirstSaveStore(new InMemoryAgentRunStore(clock), _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(6));
            throw new IOException("The connection to the database broke.");
        }, hangs: true);

        var running = Task.Run(() => new DurableAgentRunner(new SlowClient(Client(host).Chat("default"), stop.Cancel), store, time: clock)
            .StartOrResumeAsync(Request(), stop.Token), Ct);
        await store.Hanging.Task.WaitAsync(Wait, Ct);
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Wait, Ct));
        Assert.Equal(2, store.Saves);
    }

    /// <summary>The caller gives up only after the deadline of the run has interrupted the paid call, while its end is being saved.</summary>
    [Fact]
    public async Task Store_that_hangs_after_the_deadline_holds_a_later_cancellation_only_for_a_short_time()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider);
        var store = new FirstSaveStore(new InMemoryAgentRunStore(clock), static _ => throw new IOException("The connection to the database broke."), hangs: true);

        var running = new DurableAgentRunner(Client(host), store, time: clock).StartOrResumeAsync(Limited(), stop.Token);
        await provider.WaitForRequestsAsync(1, Wait, Ct);
        clock.Advance(TimeSpan.FromSeconds(20));
        await store.Hanging.Task.WaitAsync(Wait, Ct);
        await stop.CancelAsync();
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Wait, Ct));
    }

    /// <summary>The lease expires by itself, so a store that hangs while it is being released must not hold the answer of the run.</summary>
    [Fact]
    public async Task Lease_that_cannot_be_released_holds_the_caller_only_for_a_short_time()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider);
        var store = new HangingReleaseStore(new InMemoryAgentRunStore(clock));

        var running = new DurableAgentRunner(Client(host), store, time: clock).StartOrResumeAsync(Request(), stop.Token);
        await provider.WaitForRequestsAsync(1, Wait, Ct);
        await stop.CancelAsync();
        await store.Releasing.Task.WaitAsync(Wait, Ct);
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));
    }

    /// <summary>The first save reached the database although it failed, and the sink of its audit event does not answer.</summary>
    [Fact]
    public async Task Audit_that_hangs_after_a_recovered_save_holds_a_cancellation_only_for_a_short_time()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var store = new FirstSaveStore(inner, async save =>
        {
            await save();
            throw new IOException("The connection to the database broke.");
        });
        var sink = new AuditSink { HangsOn = nameof(AgentRunStatus.Completed) };
        var runner = new DurableAgentRunner(Client(host), store, time: clock)
        {
            AuditEvents = new AiAuditEmitter([sink], Microsoft.Extensions.Logging.Abstractions.NullLogger<AiAuditEmitter>.Instance),
        };

        var running = runner.StartOrResumeAsync(Request(), stop.Token);
        await sink.Hanging.Task.WaitAsync(Wait, Ct);
        await stop.CancelAsync();
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Wait, Ct));
        Assert.Equal(AgentRunStatus.Completed, Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct)).Status);
    }

    /// <summary>A refusal of the store (the version changed, the lease was lost) is an answer and not an error.</summary>
    [Fact]
    public async Task Refused_save_of_an_answer_is_not_repeated()
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var store = new FirstSaveStore(new InMemoryAgentRunStore(), static _ => Task.FromResult<AgentRunRecord?>(null));

        await new DurableAgentRunner(Client(host), store).StartOrResumeAsync(Request(), Ct);

        Assert.Equal(1, store.Saves);
    }

    /// <summary>A paid turn that ends the run is saved like any other one: an answer over the cost limit, and a turn that was charged for without an answer.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Turn_that_ends_the_run_is_saved_again_after_an_error_of_the_store(bool withoutAnswer, bool savedBeforeTheError)
    {
        await using var provider = new FaultyProvider(withoutAnswer ? FailedAnswer() : Recorded(OpenAIAnswer));
        using var host = OpenAIHost(provider, "USD");
        var store = new FirstSaveStore(new InMemoryAgentRunStore(), async save =>
        {
            if (savedBeforeTheError) await save();
            throw new IOException("The connection to the database broke.");
        });

        var stopped = await new DurableAgentRunner(Client(host), store).StartOrResumeAsync(Budgeted("0.000001"), Ct);

        Assert.Equal((AgentRunStatus.LimitExceeded, AgentRunLimitReason.MaxTotalCost), (stopped.Run.Status, stopped.Run.LimitReason));
        Assert.True(stopped.Run.TotalCost > 0m);
        Assert.Equal((2, 1), (store.Saves, provider.Connections));
    }

    /// <summary>The end of a run gives one audit event, whether or not the save that failed had reached the database.</summary>
    [Theory]
    [InlineData(false, AgentRunStatus.Completed)]
    [InlineData(true, AgentRunStatus.Completed)]
    [InlineData(true, AgentRunStatus.LimitExceeded)]
    public async Task End_of_a_run_saved_with_an_error_has_one_audit_event(bool savedBeforeTheError, AgentRunStatus expected)
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var sink = new AuditSink();
        var store = new FirstSaveStore(new InMemoryAgentRunStore(), async save =>
        {
            if (savedBeforeTheError) await save();
            throw new IOException("The connection to the database broke.");
        });
        var runner = new DurableAgentRunner(Client(host), store)
        {
            AuditEvents = new AiAuditEmitter([sink], Microsoft.Extensions.Logging.Abstractions.NullLogger<AiAuditEmitter>.Instance),
        };

        var result = await runner.StartOrResumeAsync(expected == AgentRunStatus.Completed ? Request() : Budgeted("0.000001"), Ct);

        Assert.Equal((expected, true), (result.Run.Status, result.ExecutedAnyStep));
        Assert.Equal(["Running", expected.ToString()], sink.Statuses);   // the start and the end of the run
    }

    /// <summary>A cost and a currency that went through JSON (a cache, a gateway of the application) are read alike.</summary>
    [Fact]
    public async Task Currency_as_a_JSON_value_agrees_with_the_limit_of_the_run()
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var client = new LoopClient(Client(host).Chat("default"), async (history, ask) =>
        {
            var response = await ask(history);
            foreach (var key in (string[])[ZiarnoKeys.Cost, ZiarnoKeys.Currency])
            {
                response.AdditionalProperties![key] = System.Text.Json.JsonSerializer.SerializeToElement(response.AdditionalProperties[key]);
            }

            return response;
        });

        var run = (await new DurableAgentRunner(client, new InMemoryAgentRunStore()).StartOrResumeAsync(Budgeted("10"), Ct)).Run;

        Assert.Equal((AgentRunStatus.Completed, "USD"), (run.Status, run.Currency));
        Assert.True(run.TotalCost > 0m);
    }

    /// <summary>Recording the usage takes longer than the store has for saving; the time for saving starts only after it.</summary>
    [Fact]
    public async Task Slow_accounting_of_a_cancelled_call_does_not_use_up_the_time_for_saving()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider, sink: new SlowSink(() => clock.Advance(TimeSpan.FromSeconds(11))));
        var store = new InMemoryAgentRunStore(clock);

        var running = new DurableAgentRunner(Client(host), new TokenHonouringStore(store), time: clock).StartOrResumeAsync(Budgeted("10"), stop.Token);
        await provider.WaitForRequestsAsync(1, Wait, Ct);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));

        await AssertPaidAndReadyAsync(store);
    }

    /// <summary>The caller cancels while the write is finishing: its result is known, so the next worker finds it instead of an open marker.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_of_a_tool_that_ends_after_the_cancellation_is_saved(bool approved)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var store = new InMemoryAgentRunStore();
        var request = Request(approved ? ToolWriteMode.Suggest : ToolWriteMode.AutoExecute);
        var runner = new DurableAgentRunner(Client(host), new TokenHonouringStore(store), new Toolbox().Write(WriteFunction(stop.Cancel), trusted: true));

        if (approved)
        {
            var paused = (await runner.StartOrResumeAsync(request, Ct)).Run;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ResolveApprovalAndResumeAsync(
                "firma", "jan", paused.RunId, new AgentRunApprovalDecision(paused.PendingApproval!.ApprovalId, Approved: true), request, stop.Token));
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.StartOrResumeAsync(request, stop.Token));
        }

        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((AgentRunStatus.Running, null, null), (run.Status, run.ActiveToolCall, run.LeaseOwner));
        Assert.StartsWith("done:", Assert.Single(run.Messages, m => m.ToolResults is not null).ToolResults![0].ResultText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Store_that_does_not_answer_holds_a_cancellation_only_for_a_short_time()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider);
        var store = new StuckStore(new InMemoryAgentRunStore(clock));

        var running = new DurableAgentRunner(Client(host), store, time: clock).StartOrResumeAsync(Request(), stop.Token);
        await provider.WaitForRequestsAsync(1, Wait, Ct);
        await stop.CancelAsync();
        await store.Saving.Task.WaitAsync(Wait, Ct);
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));
    }

    /// <summary>The journal refused the call, so its marker is taken back; a store that hangs then holds the cancellation as briefly as elsewhere.</summary>
    [Fact]
    public async Task Store_that_hangs_on_a_tool_that_did_not_start_holds_a_cancellation_only_for_a_short_time()
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var writes = 0;
        var store = new StuckStore(new InMemoryAgentRunStore(clock)) { Stuck = false };
        var journal = new ClaimRecorder(new InMemoryToolExecutionJournal(), () =>
        {
            store.Stuck = true;
            stop.Cancel();
            throw new IOException("The connection to the database broke.");
        });

        var running = new DurableAgentRunner(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true), toolJournal: journal, time: clock)
            .StartOrResumeAsync(Request(), stop.Token);
        await store.Saving.Task.WaitAsync(Wait, Ct);
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAnyAsync<Exception>(() => running.WaitAsync(Wait, Ct));
        Assert.True(running.IsCompleted);
        Assert.Equal(0, writes);
    }

    // ---------- a store that does not answer ----------

    /// <summary>The store never ends the saving of a paid answer. The run has a limit of 10 s, and the caller cancels or only waits.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_of_a_paid_answer_that_never_ends_holds_the_caller_only_for_a_limited_time(bool cancelCaller)
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var saving = new HeldSave();
        var store = new FirstSaveStore(new InMemoryAgentRunStore(clock), saving.RunAsync);
        var request = Limited();
        Assert.Equal(TimeSpan.FromSeconds(10), request.Limits.MaxDuration);

        var running = new DurableAgentRunner(Client(host), store, time: clock).StartOrResumeAsync(request, stop.Token);
        await saving.Started.Task.WaitAsync(Wait, Ct);
        if (cancelCaller) await stop.CancelAsync();
        for (var i = 0; i < 18; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(30, Ct);
        }

        if (cancelCaller)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));
        }
        else
        {
            await AssertSaveUnknownAsync(running);
        }

        Assert.Equal((1, 1), (store.Saves, provider.Connections));
        saving.Release.TrySetResult();
    }

    /// <summary>The database is back after 90 s, past the deadline of the run: the answer came before the deadline, so the run ends normally.</summary>
    [Fact]
    public async Task Save_that_ends_after_a_longer_break_of_the_store_completes_the_run()
    {
        var clock = Clock();
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var saving = new HeldSave();
        var store = new FirstSaveStore(new InMemoryAgentRunStore(clock), saving.RunAsync);

        var running = new DurableAgentRunner(Client(host), store, time: clock).StartOrResumeAsync(Limited(), Ct);
        await saving.Started.Task.WaitAsync(Wait, Ct);
        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.False(running.IsCompleted);
        saving.Release.TrySetResult();
        var run = (await running.WaitAsync(Wait, Ct)).Run;

        Assert.Equal((AgentRunStatus.Completed, "106838"), (run.Status, run.FinalText));
        Assert.Equal((1, 1), (store.Saves, provider.Connections));
    }

    /// <summary>
    /// It is unknown whether the answer is saved. The lease is neither renewed nor released: until it ends nobody pays for the same turn, and a late
    /// saving still counts. Once somebody has taken the run over, a late saving changes nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_with_an_unknown_save_is_not_paid_for_again_until_its_lease_expires(bool savedLate)
    {
        var clock = Clock();
        await using var provider = new FaultyProvider(Recorded(FinalText), Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var saving = new HeldSave();
        var runner = new DurableAgentRunner(Client(host), new FirstSaveStore(inner, saving.RunAsync), time: clock);
        var request = Request() with { Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromMinutes(10) } };

        var running = runner.StartOrResumeAsync(request, Ct);
        await saving.Started.Task.WaitAsync(Wait, Ct);
        clock.Advance(TimeSpan.FromMinutes(2));
        await AssertSaveUnknownAsync(running);

        var leaseUntil = Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct)).LeaseUntilUtc;
        Assert.NotNull(leaseUntil);
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(31));   // a renewal would come every 30 s
            await Task.Delay(30, Ct);
        }

        Assert.Equal(leaseUntil, Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct)).LeaseUntilUtc);
        var waiting = await runner.StartOrResumeAsync(request, Ct);
        Assert.Equal((true, false, 1), (waiting.LeaseContended, waiting.ExecutedAnyStep, provider.Connections));

        if (savedLate)
        {
            saving.Release.TrySetResult();
            Assert.NotNull(await saving.Saved.Task.WaitAsync(Wait, Ct));
        }
        else
        {
            clock.Advance(TimeSpan.FromMinutes(11));
        }

        var done = await runner.StartOrResumeAsync(request, Ct);

        Assert.Equal((AgentRunStatus.Completed, !savedLate), (done.Run.Status, done.ExecutedAnyStep));
        Assert.Equal(savedLate ? 1 : 2, provider.Connections);
        if (!savedLate)
        {
            saving.Release.TrySetResult();
            Assert.Null(await saving.Saved.Task.WaitAsync(Wait, Ct));
        }

        Assert.Single(Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct)).Steps);
    }

    /// <summary>Both attempts end with an error. When a read shows that nothing is saved, the error of the store comes out and the run can be resumed at once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_save_is_told_apart_from_an_unknown_one(bool readFails)
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore();

        var error = await Record.ExceptionAsync(() => new DurableAgentRunner(Client(host), new BrokenStore(inner, readFails)).StartOrResumeAsync(Request(), Ct));

        var run = Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct));
        if (readFails)
        {
            var unknown = Assert.IsType<TimeoutException>(error);
            Assert.Equal(run.RunId, unknown.Data[DurableAgentRunner.RunIdContextKey] as string);
            Assert.IsType<IOException>(unknown.InnerException);
        }
        else
        {
            Assert.IsType<IOException>(error);
        }

        Assert.Equal((AgentRunStatus.Running, readFails), (run.Status, run.LeaseOwner is not null));
    }

    /// <summary>The model turn is saved, and the store hangs on a request for approval or on the result of a tool that has run.</summary>
    [Theory]
    [InlineData(ToolWriteMode.Suggest, 0)]
    [InlineData(ToolWriteMode.AutoExecute, 1)]
    public async Task Save_of_an_approval_request_or_a_tool_result_that_never_ends_has_a_limit(ToolWriteMode mode, int expectedWrites)
    {
        var clock = Clock();
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var store = new FirstSaveStore(inner, static save => save(), hangs: true);

        var running = new DurableAgentRunner(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true), time: clock)
            .StartOrResumeAsync(Request(mode), Ct);
        await store.Hanging.Task.WaitAsync(Wait, Ct);
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromMinutes(2));

        await AssertSaveUnknownAsync(running);
        var run = Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((AgentRunStatus.Running, expectedWrites, expectedWrites == 1), (run.Status, writes, run.ActiveToolCall is not null));
        Assert.NotNull(run.LeaseOwner);
        Assert.Equal((2, 1), (store.Saves, provider.Connections));
    }

    /// <summary>The start marker did not arrive, so the tool has not started. The lease is released, and a resume runs the tool once.</summary>
    [Fact]
    public async Task Start_marker_that_is_never_saved_has_a_limit_and_does_not_block_the_tool()
    {
        var clock = Clock();
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var store = new StuckMarkerStore(inner);
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);

        var running = new DurableAgentRunner(Client(host), store, toolbox, time: clock).StartOrResumeAsync(Request(), Ct);
        await store.Marking.Task.WaitAsync(Wait, Ct);
        clock.Advance(TimeSpan.FromMinutes(2));
        await AssertSaveUnknownAsync(running);
        Assert.Equal(0, writes);

        var done = await new DurableAgentRunner(Client(host), inner, toolbox, time: clock).StartOrResumeAsync(Request(), Ct);

        Assert.Equal((AgentRunStatus.Completed, 1, 2), (done.Run.Status, writes, provider.Connections));
    }

    /// <summary>
    /// The journal refused, and the store hung on the removal of the start mark. The error of the journal comes out, but the lease stays, because a late
    /// removal is accepted only under it. A later resume then runs the tool once instead of taking it for uncertain.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_marker_that_is_taken_back_late_does_not_make_the_tool_uncertain(bool cancelCaller)
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (writes, refusals) = (0, 1);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var saving = new HeldSave();
        var store = new FirstSaveStore(inner, saving.RunAsync, held: 2);   // 1: the turn of the model, 2: the removal of the mark
        void Refuse()
        {
            if (refusals-- <= 0) return;
            if (cancelCaller) stop.Cancel();   // the journal answers after the cancellation
            else throw new IOException("The connection to the database broke.");
        }

        var journal = new ClaimRecorder(new InMemoryToolExecutionJournal(), claimed: cancelCaller ? Refuse : () => { }, claiming: cancelCaller ? null : Refuse);
        var request = Request() with { Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromMinutes(10) } };
        var runner = new DurableAgentRunner(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true), toolJournal: journal, time: clock);

        var running = runner.StartOrResumeAsync(request, stop.Token);
        await saving.Started.Task.WaitAsync(Wait, Ct);
        clock.Advance(TimeSpan.FromMinutes(2));
        var error = await Record.ExceptionAsync(() => running.WaitAsync(Wait, Ct));

        Assert.True(cancelCaller ? error is OperationCanceledException : error is IOException, $"{error}");
        Assert.Equal((await inner.ListRunsAsync("firma", cancellationToken: Ct)).Single().RunId, error!.Data[DurableAgentRunner.RunIdContextKey]);
        var held = Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((true, true), (held.LeaseOwner is not null, held.ActiveToolCall is not null));
        saving.Release.TrySetResult();
        Assert.NotNull(await saving.Saved.Task.WaitAsync(Wait, Ct));
        clock.Advance(TimeSpan.FromMinutes(15));
        var done = await runner.StartOrResumeAsync(request, Ct);
        Assert.Equal((AgentRunStatus.Completed, 1, 2), (done.Run.Status, writes, provider.Connections));
    }

    [Fact]
    public async Task Cancellation_after_the_lease_was_taken_over_changes_nothing_in_the_run()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider);
        var store = new InMemoryAgentRunStore();

        var running = new DurableAgentRunner(Client(host), store).StartOrResumeAsync(Request(), stop.Token);
        await provider.WaitForRequestsAsync(1, Wait, Ct);
        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        await store.ReleaseLeaseAsync("firma", run.RunId, run.LeaseFence, Ct);
        Assert.NotNull(await store.TryAcquireLeaseAsync("firma", run.RunId, "other", TimeSpan.FromMinutes(2), Ct));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));

        run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal(("other", 0m, 0), (run.LeaseOwner, run.TotalCost, run.Steps.Count));
    }

    /// <summary>A cancelled turn between two failed ones neither counts as a failure nor starts the count again.</summary>
    [Fact]
    public async Task Cancelled_turn_does_not_change_the_count_of_provider_failures()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider([.. Enumerable.Repeat(FaultyReply.ServerError(), 19), FaultyReply.Silent(), FaultyReply.ServerError()]);
        using var host = Host(provider, breakAfterFailures: 1000);
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore());
        for (var i = 0; i < 19; i++)
        {
            await Assert.ThrowsAsync<LlmException>(() => runner.StartOrResumeAsync(Request(), Ct));
        }

        var running = runner.StartOrResumeAsync(Request(), stop.Token);
        await provider.WaitForRequestsAsync(20, Wait, Ct);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));

        Assert.Equal(AgentRunStatus.Failed, (await runner.StartOrResumeAsync(Request(), Ct)).Run.Status);
    }

    // ---------- the deadline ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_for_the_admission_of_a_step_ends_at_the_deadline(bool activity)
    {
        var clock = Clock();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task HangAsync(CancellationToken ct)
        {
            waiting.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }

        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(clock), time: clock,
            activityCoordinator: activity ? new HangingActivities(HangAsync) : null,
            contextVerifier: activity ? null : Verifier(async (_, ct) => await HangAsync(ct)));

        var running = runner.StartOrResumeAsync(Limited() with { ActivityOwner = activity ? new AiActivityOwner("app", "jan") : null }, Ct);
        await waiting.Task.WaitAsync(Wait, Ct);
        clock.Advance(TimeSpan.FromSeconds(20));
        var result = await running.WaitAsync(Wait, Ct);

        AssertDeadline(result.Run, "max_duration");
        Assert.Null(result.Run.LeaseOwner);
        Assert.Equal(0, provider.Connections);
    }

    /// <summary>The verification ignores the cancellation and comes back after the deadline, and so does the client.</summary>
    [Fact]
    public async Task Model_call_does_not_start_after_the_deadline()
    {
        var clock = Clock();
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var client = new SlowClient(Client(host).Chat("default"), static () => { });
        var runner = new DurableAgentRunner(client, new InMemoryAgentRunStore(clock), time: clock,
            contextVerifier: Verifier((_, _) => { clock.Advance(TimeSpan.FromSeconds(20)); return Task.CompletedTask; }));

        var result = await runner.StartOrResumeAsync(Limited(), Ct);

        AssertDeadline(result.Run, "max_duration");
        Assert.Equal(0, provider.Connections);
    }

    [Theory]
    [InlineData("verification", false)]
    [InlineData("marker", false)]
    [InlineData("marker", true)]
    [InlineData("claim", true)]
    [InlineData("policy", false)]
    public async Task Tool_does_not_start_after_the_deadline(string late, bool journal)
    {
        var clock = Clock();
        var writes = 0;
        var step = 0;
        var steps = new ClaimRecorder(new InMemoryToolExecutionJournal(clock), () => Pass("claim"));
        void Pass(string where)
        {
            if (where == late)
            {
                clock.Advance(TimeSpan.FromSeconds(20));
            }
        }

        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), new SlowMarkerStore(new InMemoryAgentRunStore(clock), () => Pass("marker")),
            new Toolbox().Write(WriteFunction(() => writes++), trusted: true), time: clock,
            toolJournal: journal ? steps : null,
            contextVerifier: Verifier((_, _) => { if (++step == 2) { Pass("verification"); } return Task.CompletedTask; }));

        var result = await runner.StartOrResumeAsync(Limited() with
        {
            WritePolicyVerifierAsync = (_, _) =>
            {
                Pass("policy");
                return ValueTask.FromResult<ToolWritePolicySnapshot?>(new ToolWritePolicySnapshot(ToolWriteMode.AutoExecute, "v1"));
            },
        }, Ct);

        Assert.Equal(0, writes);
        Assert.Equal((AgentRunStatus.LimitExceeded, AgentRunLimitReason.MaxDuration), (result.Run.Status, result.Run.LimitReason));
        if (late != "policy")
        {
            AssertDeadline(result.Run, "max_duration");
        }

        if (journal && late == "marker")
        {
            Assert.Empty(steps.Claimed);   // The deadline expired before the journal was called.
        }
        else if (journal)
        {
            Assert.Null(await steps.GetAsync(result.Run.Tenant, Assert.Single(steps.Claimed), Ct));   // nothing to recover
        }
    }

    [Fact]
    public async Task Call_started_by_another_worker_stays_uncertain_when_the_verification_passes_the_deadline()
    {
        var clock = Clock();
        var store = new InMemoryAgentRunStore(clock);
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        await Assert.ThrowsAsync<IOException>(() => new DurableAgentRunner(
            Client(host), new DurableAgentRunRecoveryTests.CrashOnceOnToolCheckpointStore(store), toolbox, time: clock).StartOrResumeAsync(Limited(), Ct));

        var result = await new DurableAgentRunner(Client(host), store, toolbox, time: clock,
            contextVerifier: Verifier(async (_, ct) => { clock.Advance(TimeSpan.FromSeconds(20)); await Task.Delay(Timeout.Infinite, ct); }))
            .StartOrResumeAsync(Limited(), Ct).WaitAsync(Wait, Ct);

        AssertDeadline(result.Run, "ToolExecutionUncertain");
        Assert.Equal(1, writes);
    }

    // ---------- helpers ----------

    private static AgentRunRequest Budgeted(string max) => Request() with
    {
        Limits = new AgentRunLimits { MaxTotalCost = decimal.Parse(max, System.Globalization.CultureInfo.InvariantCulture), Currency = "USD" },
    };

    private static async Task AssertPaidAndReadyAsync(InMemoryAgentRunStore store)
    {
        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.Equal((AgentRunStatus.Running, null), (run.Status, run.LeaseOwner));
        Assert.True(run.TotalCost > 0m);
    }

    /// <summary>The run identifier tells the error of the runner from the <see cref="TimeoutException"/> of the wait in the test itself.</summary>
    private static async Task AssertSaveUnknownAsync(Task<AgentRunExecutionResult> running)
    {
        var error = await Assert.ThrowsAsync<TimeoutException>(() => running.WaitAsync(Wait, Ct));
        Assert.NotNull(error.Data[DurableAgentRunner.RunIdContextKey]);
    }

    private static async Task<(AgentRunRecord Run, int Writes)> RunAsync(IChatClient client)
    {
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        var result = await new DurableAgentRunner(client, new InMemoryAgentRunStore(), toolbox).StartOrResumeAsync(Request(), Ct);
        return (result.Run, writes);
    }

    private static List<FunctionCallContent> Calls(ChatResponse response) => [.. response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()];

    private static ChatMessage Result(string callId) => new(ChatRole.Tool, [new FunctionResultContent(callId, "done by the client")]);

    private static ChatResponse Joined(ChatResponse last, IList<ChatMessage> messages, ChatFinishReason? finish) =>
        new(messages) { FinishReason = finish, Usage = last.Usage, ModelId = last.ModelId, AdditionalProperties = last.AdditionalProperties };

    /// <summary>The recorded response with its write call repeated under other identifiers.</summary>
    private static FaultyReply TwoCalls(string first, string second) => Changed(WriteCall, root =>
    {
        var content = root["content"]!.AsArray();
        content.Add(content[0]!.DeepClone());
        content[0]!["id"] = first;
        content[1]!["id"] = second;
    });

    private static FaultyReply FailedAnswer() => Changed(OpenAIAnswer, static root => root["status"] = "failed");

    private static ServiceProvider OpenAIHost(FaultyProvider provider, string? currency, int retries = 0)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = retries;
            o.Retry.BaseDelayMs = o.Retry.MaxDelayMs = 1;
            o.Providers["p"] = new() { Type = "OpenAI", Endpoint = provider.Url, ApiKey = "test-key" };
            o.Models["m"] = new()
            {
                Provider = "p",
                Model = "gpt-6-luna",
                Pricing = currency is null ? null : new() { Currency = currency, InputPerMillion = 1.00m, OutputPerMillion = 5.00m },
            };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static ZiarnoContextVerifier Verifier(Func<ZiarnoContext, CancellationToken, Task> wait) => new(async (context, ct) =>
    {
        await wait(context, ct);
        return ZiarnoContextVerification.Verified(context);
    });

    /// <summary>A client that asks the model several times, or returns the answer in another shape.</summary>
    private sealed class LoopClient(
        IChatClient inner, Func<IReadOnlyList<ChatMessage>, Func<IEnumerable<ChatMessage>, Task<ChatResponse>>, Task<ChatResponse>> loop) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            loop([.. messages], m => InnerClient.GetResponseAsync(m, options, cancellationToken));
    }

    private sealed class SlowSink(Action wait) : ILlmUsageSink
    {
        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            wait();
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_journal_grant_is_returned_without_holding_the_run_or_starting_the_tool(bool cancel)
    {
        var clock = Clock();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var writes = 0;
        var store = new InMemoryAgentRunStore(clock);
        var journal = new HeldClaimJournal();
        var request = Request() with { Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromMinutes(10) } };
        var runner = new DurableAgentRunner(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true),
            toolJournal: journal, time: clock);
        var running = runner.StartOrResumeAsync(request, stop.Token);
        try
        {
            await journal.Started.Task.WaitAsync(Wait, Ct);
            if (cancel) await stop.CancelAsync();
            else clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
            var error = await Record.ExceptionAsync(() => running.WaitAsync(Wait, Ct));
            Assert.True(running.IsCompleted, "The journal ignored cancellation and held the run.");
            Assert.True(cancel ? error is OperationCanceledException : error is TimeoutException, $"{error}");
            Assert.Equal(0, writes);
            Assert.Null(Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct)).ActiveToolCall);

            var busy = await Assert.ThrowsAsync<ToolExecutionException>(() => runner.StartOrResumeAsync(request, Ct).WaitAsync(Wait, Ct));
            Assert.Equal(ToolExecutionErrorKind.InProgress, busy.Kind);
            Assert.False(Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct)).IsTerminal);
        }
        finally
        {
            journal.Deliver.TrySetResult();
        }

        Assert.True(await journal.Released.Task.WaitAsync(Wait, Ct));
        var done = await runner.StartOrResumeAsync(request, Ct);
        Assert.Equal((AgentRunStatus.Completed, 1, 2), (done.Run.Status, writes, provider.Connections));
    }

    [Fact]
    public async Task A_journal_that_ignores_cancellation_does_not_hold_an_existing_claim()
    {
        var journal = new HeldClaimJournal();
        var request = new ToolExecutionRequest("company", "step", "buyer", "read", "v1", new string('a', 64), TimeSpan.FromDays(1));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = JournaledAIFunction.ClaimStartedAsync(journal, request, TimeSpan.FromMinutes(2), stop.Token);
        try
        {
            await journal.Started.Task.WaitAsync(Wait, Ct);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Wait, Ct));
        }
        finally
        {
            journal.Deliver.TrySetResult();
        }

        Assert.False(journal.Released.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shorter_store_timeout_while_undoing_a_start_mark_keeps_the_lease(bool canceled)
    {
        var clock = Clock();
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var saving = new HeldSave();
        var store = new FirstSaveStore(inner, save =>
        {
            _ = saving.RunAsync(save);
            return Task.FromException<AgentRunRecord?>(canceled ? new OperationCanceledException() : new TimeoutException());
        }, held: 2);
        var journal = new ClaimRecorder(new InMemoryToolExecutionJournal(), () => { }, () => throw new IOException("Journal unavailable."));
        var request = Request() with { Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromMinutes(10) } };
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        var runner = new DurableAgentRunner(Client(host), store, toolbox, toolJournal: journal, time: clock);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => runner.StartOrResumeAsync(request, Ct));
            var held = Assert.Single(await inner.ListRunsAsync("firma", cancellationToken: Ct));
            Assert.NotNull(held.LeaseOwner);
            Assert.NotNull(held.ActiveToolCall);
            Assert.Equal(0, writes);
        }
        finally
        {
            saving.Release.TrySetResult();
        }

        Assert.NotNull(await saving.Saved.Task.WaitAsync(Wait, Ct));
        clock.Advance(TimeSpan.FromMinutes(15));
        var resumed = await new DurableAgentRunner(Client(host), inner, toolbox, time: clock).StartOrResumeAsync(request, Ct);
        Assert.Equal((AgentRunStatus.Completed, 1, 2), (resumed.Run.Status, writes, provider.Connections));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("lost")]
    [InlineData("cancel")]
    public async Task A_saved_start_mark_without_a_reply_does_not_turn_a_pending_tool_into_an_uncertain_one(string cause)
    {
        var clock = Clock();
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var store = new StoredMarkerWithoutReply(inner);
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        var request = Request() with { Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromMinutes(10) } };
        var running = new DurableAgentRunner(Client(host), store, toolbox, time: clock).StartOrResumeAsync(request, stop.Token);
        try
        {
            await store.Stored.Task.WaitAsync(Wait, Ct);
            if (cause == "lost")
            {
                store.Reply.TrySetException(new IOException("Connection interrupted."));
                await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Wait, Ct));
            }
            else if (cause == "cancel")
            {
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Wait, Ct));
            }
            else
            {
                clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
                await AssertSaveUnknownAsync(running);
            }

            Assert.Equal(0, writes);
        }
        finally
        {
            store.Reply.TrySetResult();
        }

        var done = await new DurableAgentRunner(Client(host), inner, toolbox, time: clock).StartOrResumeAsync(request, Ct);
        Assert.Equal((AgentRunStatus.Completed, 1, 2), (done.Run.Status, writes, provider.Connections));
    }

    private sealed class StoredMarkerWithoutReply(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        public TaskCompletionSource Stored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<AgentRunRecord?> MarkToolCallStartedAsync(string tenant, string runId, int expectedVersion, Guid leaseFence,
            AgentRunActiveToolCall activeToolCall, DateTimeOffset? extendLeaseUntilUtc = null, CancellationToken cancellationToken = default)
        {
            var stored = await base.MarkToolCallStartedAsync(tenant, runId, expectedVersion, leaseFence, activeToolCall, extendLeaseUntilUtc, cancellationToken);
            Stored.TrySetResult();
            await Reply.Task;
            return stored;
        }
    }

    private sealed class HeldClaimJournal : IExistingToolExecutionJournal
    {
        private readonly InMemoryToolExecutionJournal inner = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Deliver { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            var claim = await inner.ClaimAsync(request, lease, ct);
            if (claim.Action == ToolExecutionAction.Blocked) return claim;
            Started.TrySetResult();
            await Deliver.Task;
            return claim;
        }

        public async Task<ToolExecutionClaim?> ClaimExistingAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Deliver.Task;
            return await inner.ClaimExistingAsync(request, lease, ct);
        }

        public async Task<bool> ReleaseAsync(string tenant, string executionId, Guid fence, CancellationToken ct = default)
        {
            var result = await inner.ReleaseAsync(tenant, executionId, fence, ct);
            Released.TrySetResult(result);
            return result;
        }

        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string executionId, string? actor, TimeSpan lease, CancellationToken ct = default) =>
            inner.ClaimUndoAsync(tenant, executionId, actor, lease, ct);

        public Task CompleteAsync(string tenant, string executionId, Guid fence, ToolStoredResult result, CancellationToken ct = default) =>
            inner.CompleteAsync(tenant, executionId, fence, result, ct);

        public Task MarkUncertainAsync(string tenant, string executionId, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default) =>
            inner.MarkUncertainAsync(tenant, executionId, fence, failure, ct);

        public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string executionId, CancellationToken ct = default) => inner.GetAsync(tenant, executionId, ct);

        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string executionId, CancellationToken ct = default) =>
            inner.GetEventsAsync(tenant, executionId, ct);

        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => inner.PurgeResultsAsync(tenant, olderThan, ct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false, true)]
    public async Task Losing_the_lease_only_marks_a_call_uncertain_if_the_tool_started(bool started, bool taken, bool delayed = false)
    {
        var clock = Clock();
        var store = new InMemoryAgentRunStore(clock);
        var serving = new HeldSave();
        var hadMarker = false;
        var journal = new ClaimRecorder(new InMemoryToolExecutionJournal(clock), () => { })
        {
            Releasing = async () => hadMarker = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct)).ActiveToolCall is not null,
        };
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);

        async Task Hold(CancellationToken ct)
        {
            entered.TrySetResult(ct);
            await Task.Delay(Timeout.Infinite, ct);
        }

        var tool = AIFunctionFactory.Create(async (string pozycja, string ilosc, string uzasadnienie, CancellationToken ct) =>
        {
            writes++;
            if (started) await Hold(ct);
            return pozycja;
        }, WriteTool);
        var request = Request() with
        {
            Limits = new AgentRunLimits { LeaseDuration = TimeSpan.FromMinutes(10) },
            WritePolicyVerifierAsync = async (_, ct) =>
            {
                if (!started && !entered.Task.IsCompleted) await Hold(ct);
                return new ToolWritePolicySnapshot(ToolWriteMode.AutoExecute, "v1");
            },
        };
        var runner = new DurableAgentRunner(Client(host), delayed ? new FirstSaveStore(store, serving.RunAsync, held: 2) : store, new Toolbox().Write(tool, trusted: true), toolJournal: journal, time: clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = runner.StartOrResumeAsync(request, stop.Token);
        try
        {
            var step = await entered.Task.WaitAsync(Wait, Ct);
            var held = Assert.Single(await store.ListRunsAsync(request.Tenant, cancellationToken: Ct));
            var active = Assert.IsType<AgentRunActiveToolCall>(held.ActiveToolCall);
            await store.ReleaseLeaseAsync(held.Tenant, held.RunId, held.LeaseFence, Ct);
            var other = taken ? await store.TryAcquireLeaseAsync(held.Tenant, held.RunId, "another", TimeSpan.FromMinutes(10), Ct) : null;
            for (var i = 0; i < 10 && !step.IsCancellationRequested; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(31));
                await Task.Delay(20, Ct);
            }

            if (delayed)
            {
                await serving.Started.Task.WaitAsync(Wait, Ct);
                clock.Advance(TimeSpan.FromSeconds(11));
            }
            await running.WaitAsync(Wait, Ct);
            if (delayed)
            {
                serving.Release.TrySetResult();
                Assert.NotNull(await serving.Saved.Task.WaitAsync(Wait, Ct));
                clock.Advance(TimeSpan.FromSeconds(10));
            }

            Assert.Equal(started ? 1 : 0, writes);
            var saved = await journal.GetAsync(request.Tenant, active.ExecutionId, Ct);
            if (started) Assert.Equal(ToolExecutionState.Uncertain, saved!.State);
            else
            {
                Assert.Null(saved);
                if (taken)
                {
                    Assert.NotNull(other);
                    var current = await store.GetAsync(held.Tenant, held.RunId, Ct);
                    Assert.Equal(other.Fence, current!.LeaseFence);
                    Assert.Equal(other.Version, current.Version);
                    Assert.Equal(active.ExecutionId, current.ActiveToolCall!.ExecutionId);
                }
                else
                {
                    if (!delayed) Assert.False(hadMarker);
                    var resumed = await runner.StartOrResumeAsync(request, Ct);
                    Assert.Equal((AgentRunStatus.Completed, 1, 2), (resumed.Run.Status, writes, provider.Connections));
                }
            }
        }
        finally
        {
            serving.Release.TrySetResult();
            await stop.CancelAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lost_confirmation_after_a_lease_was_returned_clears_only_the_original_marker(bool taken)
    {
        var clock = Clock();
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var inner = new InMemoryAgentRunStore(clock);
        var store = new StoredMarkerWithoutReply(inner);
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        var request = Request();
        var running = new DurableAgentRunner(Client(host), store, toolbox, time: clock).StartOrResumeAsync(request, Ct);
        await store.Stored.Task.WaitAsync(Wait, Ct);
        var held = Assert.Single(await inner.ListRunsAsync(request.Tenant, cancellationToken: Ct));
        await inner.ReleaseLeaseAsync(held.Tenant, held.RunId, held.LeaseFence, Ct);
        var other = taken ? await inner.TryAcquireLeaseAsync(held.Tenant, held.RunId, "another", TimeSpan.FromMinutes(10), Ct) : null;
        store.Reply.TrySetException(new IOException("Connection interrupted."));

        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Wait, Ct));

        Assert.Equal(0, writes);
        var current = await inner.GetAsync(held.Tenant, held.RunId, Ct);
        if (taken)
        {
            Assert.NotNull(other);
            Assert.Equal(other.Fence, current!.LeaseFence);
            Assert.Equal(other.Version, current.Version);
            Assert.Equal(held.ActiveToolCall, current.ActiveToolCall);
            return;
        }

        Assert.Null(current!.ActiveToolCall);
        var done = await new DurableAgentRunner(Client(host), inner, toolbox, time: clock).StartOrResumeAsync(request, Ct);
        Assert.Equal((AgentRunStatus.Completed, 1, 2), (done.Run.Status, writes, provider.Connections));
    }

    [Fact]
    public async Task Cancellation_while_checking_arguments_does_not_save_a_start_marker()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var store = new CountingStartStore(new InMemoryAgentRunStore());
        var writes = 0;
        var tool = new CancelOnSchema(WriteFunction(() => writes++), stop);
        var client = new SlowClient(Client(host).Chat("default"), () => tool.Armed = true);
        var toolbox = new Toolbox().Write(tool, trusted: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DurableAgentRunner(client, store, toolbox).StartOrResumeAsync(Request(), stop.Token));

        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((0, 0), (store.Markers, writes));
        Assert.Single(Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct)).Steps);
    }

    private sealed class CancelOnSchema(AIFunction inner, CancellationTokenSource stop) : DelegatingAIFunction(inner)
    {
        public bool Armed { get; set; }
        public override System.Text.Json.JsonElement JsonSchema
        {
            get
            {
                if (Armed) stop.Cancel();
                return base.JsonSchema;
            }
        }
    }

    private sealed class CountingStartStore(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        public int Markers { get; private set; }

        public override Task<AgentRunRecord?> MarkToolCallStartedAsync(string tenant, string runId, int expectedVersion, Guid leaseFence,
            AgentRunActiveToolCall activeToolCall, DateTimeOffset? extendLeaseUntilUtc = null, CancellationToken cancellationToken = default)
        {
            Markers++;
            cancellationToken.ThrowIfCancellationRequested();
            return base.MarkToolCallStartedAsync(tenant, runId, expectedVersion, leaseFence, activeToolCall, extendLeaseUntilUtc, cancellationToken);
        }
    }

    private sealed class ClaimRecorder(IToolExecutionJournal inner, Action claimed, Action? claiming = null) : IToolExecutionJournal
    {
        public List<string> Claimed { get; } = [];
        public Func<Task>? Releasing { get; init; }

        public Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            claiming?.Invoke();
            Claimed.Add(request.ExecutionId);
            var claim = inner.ClaimAsync(request, lease, ct);
            claimed();
            return claim;
        }

        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string executionId, string? actor, TimeSpan lease, CancellationToken ct = default) =>
            inner.ClaimUndoAsync(tenant, executionId, actor, lease, ct);

        public Task CompleteAsync(string tenant, string executionId, Guid fence, ToolStoredResult result, CancellationToken ct = default) =>
            inner.CompleteAsync(tenant, executionId, fence, result, ct);

        public Task MarkUncertainAsync(string tenant, string executionId, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default) =>
            inner.MarkUncertainAsync(tenant, executionId, fence, failure, ct);

        public async Task<bool> ReleaseAsync(string tenant, string executionId, Guid fence, CancellationToken ct = default)
        {
            if (Releasing is not null) await Releasing();
            return await inner.ReleaseAsync(tenant, executionId, fence, ct);
        }

        public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string executionId, CancellationToken ct = default) => inner.GetAsync(tenant, executionId, ct);

        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string executionId, CancellationToken ct = default) =>
            inner.GetEventsAsync(tenant, executionId, ct);

        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => inner.PurgeResultsAsync(tenant, olderThan, ct);
    }

    /// <summary>A function whose schema cannot be read once after <see cref="Arm"/>, so the check of its arguments fails.</summary>
    private sealed class UnreadableSchemaOnce(AIFunction inner) : DelegatingAIFunction(inner)
    {
        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override System.Text.Json.JsonElement JsonSchema =>
            Interlocked.Exchange(ref _armed, 0) == 1 ? throw new InvalidOperationException("schema") : base.JsonSchema;
    }

    /// <summary>A store that refuses to save with a cancelled token, like a database driver.</summary>
    private sealed class TokenHonouringStore(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        public override Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return base.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);
        }
    }

    /// <summary>A store that never finishes saving and ignores the cancellation.</summary>
    private sealed class HangingReleaseStore(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        public TaskCompletionSource Releasing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task ReleaseLeaseAsync(string tenant, string runId, Guid leaseFence, CancellationToken cancellationToken = default)
        {
            Releasing.TrySetResult();
            return new TaskCompletionSource().Task;
        }
    }

    private sealed class StuckStore(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        public bool Stuck { get; set; } = true;

        public TaskCompletionSource Saving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (!Stuck)
            {
                return base.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);
            }

            Saving.TrySetResult();
            return new TaskCompletionSource<AgentRunRecord?>().Task;
        }
    }

    /// <summary>The save number <c>held</c> goes through <c>first</c>; the next ones reach the store, or hang and ignore the cancellation.</summary>
    private sealed class FirstSaveStore(IAgentRunStore inner, Func<Func<Task<AgentRunRecord?>>, Task<AgentRunRecord?>> first, bool hangs = false, int held = 1)
        : DelegatingAgentRunStore(inner)
    {
        private int _saves;

        public int Saves => Volatile.Read(ref _saves);

        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            Task<AgentRunRecord?> Save() => base.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);
            if (Interlocked.Increment(ref _saves) == held)
            {
                return first(Save);
            }

            if (!hangs)
            {
                return Save();
            }

            Hanging.TrySetResult();
            return new TaskCompletionSource<AgentRunRecord?>().Task;
        }
    }

    private sealed class AuditSink : IAiAuditSink
    {
        public List<string?> Statuses { get; } = [];

        public string? HangsOn { get; init; }

        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask RecordAsync(AiAuditEvent auditEvent, CancellationToken cancellationToken)
        {
            if (auditEvent.Type == "agent.run")
            {
                Statuses.Add(auditEvent.Document.GetProperty("result").GetProperty("status").GetString());
                if (HangsOn is not null && Statuses[^1] == HangsOn)
                {
                    Hanging.TrySetResult();
                    return new(new TaskCompletionSource().Task);
                }
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A saving that waits for <see cref="Release"/> and ignores the cancellation, and only then reaches the store.</summary>
    private sealed class HeldSave
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<AgentRunRecord?> Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentRunRecord?> RunAsync(Func<Task<AgentRunRecord?>> save)
        {
            Started.TrySetResult();
            await Release.Task;
            var saved = await save();
            Saved.TrySetResult(saved);
            return saved;
        }
    }

    /// <summary>A store in which no step can be saved and, if wanted, nothing can be read.</summary>
    private sealed class BrokenStore(IAgentRunStore inner, bool readFails) : DelegatingAgentRunStore(inner)
    {
        public override Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
            Task.FromException<AgentRunRecord?>(new IOException("The connection to the database broke."));

        public override Task<AgentRunRecord?> GetAsync(string tenant, string runId, CancellationToken cancellationToken = default) =>
            readFails ? Task.FromException<AgentRunRecord?>(new IOException("The connection to the database broke.")) : base.GetAsync(tenant, runId, cancellationToken);
    }

    /// <summary>A store that never ends the saving of the start marker of a tool and ignores the cancellation.</summary>
    private sealed class StuckMarkerStore(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        public TaskCompletionSource Marking { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<AgentRunRecord?> MarkToolCallStartedAsync(string tenant, string runId, int expectedVersion, Guid leaseFence,
            AgentRunActiveToolCall activeToolCall, DateTimeOffset? extendLeaseUntilUtc = null, CancellationToken cancellationToken = default)
        {
            Marking.TrySetResult();
            return new TaskCompletionSource<AgentRunRecord?>().Task;
        }
    }

    private sealed class SlowMarkerStore(IAgentRunStore inner, Action wait) : DelegatingAgentRunStore(inner)
    {
        public override async Task<AgentRunRecord?> MarkToolCallStartedAsync(string tenant, string runId, int expectedVersion, Guid leaseFence,
            AgentRunActiveToolCall activeToolCall, DateTimeOffset? extendLeaseUntilUtc = null, CancellationToken cancellationToken = default)
        {
            var marked = await base.MarkToolCallStartedAsync(tenant, runId, expectedVersion, leaseFence, activeToolCall, extendLeaseUntilUtc, cancellationToken);
            wait();
            return marked;
        }
    }

    private sealed class HangingActivities(Func<CancellationToken, Task> wait) : IAiActivityCoordinator
    {
        public async ValueTask<AiActivityAdmission> TryBeginAsync(AiActivityOwner owner, CancellationToken cancellationToken = default)
        {
            await wait(cancellationToken);
            throw new InvalidOperationException("The wait ends only with a cancellation.");
        }

        public ValueTask BlockAsync(AiActivityOwner owner, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AiActivityDrainResult> DrainAsync(AiActivityOwner owner, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AiActivityDecision> ForgetBlockedOwnerAsync(AiActivityOwner owner, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

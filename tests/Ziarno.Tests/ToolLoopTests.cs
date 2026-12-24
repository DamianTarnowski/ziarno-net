using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>
/// The tool loop with hard limits on the real Ziarno pipeline with an OpenAI provider on a local socket. The "model"
/// responses are recordings of real Responses API responses from <c>Fixtures</c>: one call to <c>otworz_skrzynke</c> (B), two
/// calls in one round (A and C, recorded from gpt-6-luna), text. The tests check the bodies of the requests the pipeline
/// really sent (tool_choice, tools, tool results), tool execution counters, and the exceptions of the Fail mode.
/// </summary>
public sealed class ToolLoopTests : IDisposable
{
    private readonly List<ScriptedServer> _servers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _servers.ForEach(s => s.Dispose());
    }

    private ScriptedServer Server(params Reply[] script)
    {
        var server = new ScriptedServer(script);
        _servers.Add(server);
        return server;
    }

    private static ServiceProvider Build(ScriptedServer primary, Action<TaskOptions> task, ScriptedServer? fallback = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 2;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            o.Providers["glowny"] = new()
            {
                Type = "OpenAI", Endpoint = primary.Url, ApiKey = "nieistotny", TimeoutSeconds = 30,
                Settings = { ["HeadersTimeoutSeconds"] = "30", ["StreamIdleTimeoutSeconds"] = "30" },
            };
            o.Models["glowny"] = new() { Provider = "glowny", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            var options = new TaskOptions { Model = "glowny" };
            if (fallback is not null)
            {
                o.Providers["zapas"] = new() { Type = "OpenAI", Endpoint = fallback.Url, ApiKey = "nieistotny" };
                o.Models["zapas"] = new() { Provider = "zapas", Model = "gpt-6-luna", Reasoning = "low" };
                options.Fallback.Add("zapas");
            }

            task(options);
            o.Tasks["default"] = options;
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    /// <summary>The <c>otworz_skrzynke(litera)</c> tool with an execution counter; optionally throws an exception.</summary>
    private sealed class Skrzynka(bool throws = false)
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public AIFunction Tool() => AIFunctionFactory.Create(
            (string litera) =>
            {
                Interlocked.Increment(ref _calls);
                return throws
                    ? throw new InvalidOperationException($"Uczeń Jan Kowalski-Tajny nie ma skrzynki {litera}")
                    : $"Skrzynka {litera}: kartka.";
            },
            "otworz_skrzynke",
            "Otwiera skrzynkę o podanej literze.");
    }

    private static readonly AIFunction Pomnoz = AIFunctionFactory.Create((int a, int b) => a * b, "pomnoz", "Mnoży dwie liczby.");

    private static async Task<ChatResponse> RunAsync(IChatClient chat, ChatOptions options, bool streaming) => streaming
        ? await chat.GetStreamingResponseAsync("Otwórz skrzynki.", options, Ct).ToChatResponseAsync(Ct)
        : await chat.GetResponseAsync("Otwórz skrzynki.", options, Ct);

    private static List<string?> ToolOutputs(JsonNode body) =>
        [.. body["input"]!.AsArray().Where(i => (string?)i!["type"] == "function_call_output").Select(i => (string?)i!["output"])];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Draft_can_be_sealed_only_after_the_Ziarno_loop_has_fully_finished(bool streaming)
    {
        var server = Server(streaming ? Reply.CallSse : Reply.CallJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, _ => { });
        var skrzynka = new Skrzynka();
        var journal = new ToolExecutionTests.MemoryJournal();
        var box = new Toolbox().Write(skrzynka.Tool().WithJournal(journal, new()
        {
            Version = "draft-v1", ExecutionId = (_, _) => "synthetic-step-1", ResultRetention = TimeSpan.FromDays(1),
        }), trusted: true);
        var session = box.ForDrafts(new("firma-a", "user-a", ToolWriteMode.Suggest), new()
        {
            Resource = new("project", "synthetic-7"), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AuthorizeAsync = (_, _) => ValueTask.CompletedTask,
        });
        var options = new ChatOptions { Tools = session.Tools };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        Assert.Throws<ToolDraftException>(() => session.Seal());
        await RunAsync(chat, options, streaming);
        var draft = Assert.Single(session.Seal());

        Assert.Equal("synthetic-step-1", draft.BaseExecutionId);
        Assert.Equal(64, draft.Id.Length);
        Assert.Equal(0, skrzynka.Calls);
        Assert.Equal(0, journal.Claims);
        Assert.False(draft.Guard.Held);
        Assert.Equal(2, server.Bodies.Count);
        Assert.Throws<ToolDraftException>(() => session.Seal());
        await Assert.ThrowsAsync<ToolDraftException>(() => RunAsync(chat, options, streaming));
        Assert.Equal(2, server.Bodies.Count); // Single use is enforced before the model is called again.
    }

    [Fact]
    public async Task Interrupted_stream_with_a_prepared_draft_does_not_allow_Seal()
    {
        var server = Server(Reply.CallSse, Reply.TextSse);
        using var host = Build(server, _ => { });
        var journal = new ToolExecutionTests.MemoryJournal();
        var session = new Toolbox().Write(new Skrzynka().Tool().WithJournal(journal, new()
        {
            Version = "draft-v1", ExecutionId = (_, _) => "synthetic-step-1", ResultRetention = TimeSpan.FromDays(1),
        }), trusted: true).ForDrafts(new("firma-a", "user-a", ToolWriteMode.Suggest), new()
        {
            Resource = new("project", "synthetic-7"), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AuthorizeAsync = (_, _) => ValueTask.CompletedTask,
        });
        var resultSeen = false;
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Otwórz skrzynki.", new ChatOptions { Tools = session.Tools }, Ct))
        {
            if (update.Contents.OfType<FunctionResultContent>().Any())
            {
                resultSeen = true;
                break;
            }
        }

        Assert.True(resultSeen);
        Assert.Equal(ToolDraftFailure.NotComplete, Assert.Throws<ToolDraftException>(() => session.Seal()).Reason);
        Assert.Equal(0, journal.Claims);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Draft_requires_the_end_of_the_outer_stream_even_after_the_total_cost_metadata(bool complete)
    {
        var server = Server(Reply.CallSse, Reply.TextSse); // Two existing recordings, no made-up model response.
        using var host = Build(server, _ => { });
        host.GetRequiredService<IOptions<ZiarnoOptions>>().Value.Models["glowny"].Pricing = new()
        {
            InputPerMillion = 1m, CachedInputPerMillion = 1m, OutputPerMillion = 1m,
        };
        var journal = new ToolExecutionTests.MemoryJournal();
        var session = new Toolbox().Write(new Skrzynka().Tool().WithJournal(journal, new()
        {
            Version = "draft-v1", ExecutionId = (_, _) => "synthetic-cost-tail-1", ResultRetention = TimeSpan.FromDays(1),
        }), trusted: true).ForDrafts(new("firma-a", "user-a", ToolWriteMode.Suggest), new()
        {
            Resource = new("project", "synthetic-7"), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AuthorizeAsync = (_, _) => ValueTask.CompletedTask,
        });
        using var usage = UsageScope.Begin();
        var updates = host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Otwórz skrzynki.",
            new ChatOptions { Tools = session.Tools }, Ct).GetAsyncEnumerator(Ct);
        var tailSeen = false;
        try
        {
            while (await updates.MoveNextAsync())
            {
                var update = updates.Current;
                var priced = usage.Records.Where(record => record.Operation == "chat" && record.Cost is > 0).ToArray();
                // Metadata of an inner round carries the cost of one round; only the final CallCost has the sum of both positive costs.
                if (priced.Length != 2 || update.AdditionalProperties?.TryGetValue(ZiarnoKeys.Cost, out var value) != true
                    || value is not decimal cost || cost != priced.Sum(record => record.Cost!.Value)) continue;
                tailSeen = true;
                Assert.Empty(update.Contents);
                Assert.Equal(ToolDraftFailure.NotComplete, Assert.Throws<ToolDraftException>(() => session.Seal()).Reason);
                if (complete) Assert.False(await updates.MoveNextAsync()); // Only this step finishes the whole outer enumeration.
                break;
            }
        }
        finally
        {
            await updates.DisposeAsync();
        }

        Assert.True(tailSeen);
        Assert.Equal(2, server.Bodies.Count);
        Assert.Equal(0, journal.Claims);
        if (complete) Assert.Single(session.Seal());
        else Assert.Equal(ToolDraftFailure.NotComplete, Assert.Throws<ToolDraftException>(() => session.Seal()).Reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Write_limit_resets_between_turns_and_does_not_disable_tools(bool streaming, bool concurrent)
    {
        // The same recordings of real responses as for MaxToolCalls; only the domain callbacks are custom.
        var calls = streaming ? Reply.ParallelSse : Reply.ParallelJson;
        var text = streaming ? Reply.TextSse : Reply.TextJson;
        var server = Server(calls, text, calls, text);
        using var host = Build(server, task => task.MaxWriteCalls = 1);
        host.GetRequiredService<IOptions<ZiarnoOptions>>().Value.Tools.Concurrent = concurrent;
        var skrzynka = new Skrzynka();
        var tools = new Toolbox().Write(skrzynka.Tool(), trusted: true).Read(Pomnoz, trusted: true)
            .For(new ToolContext("firma-syntetyczna"));
        var options = new ChatOptions { Tools = tools };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        await RunAsync(chat, options, streaming);
        await RunAsync(chat, options, streaming);

        Assert.Equal(2, skrzynka.Calls); // One write in each turn with the same Toolbox list.
        Assert.Equal(4, server.Bodies.Count);
        foreach (var index in new[] { 1, 3 })
        {
            var afterWrite = JsonNode.Parse(server.Bodies[index])!;
            Assert.Null(afterWrite["tool_choice"]); // The write limit alone does not disable reads.
            Assert.Equal(2, afterWrite["tools"]!.AsArray().Count);
            var outputs = ToolOutputs(afterWrite);
            Assert.Equal(2, outputs.Count);
            Assert.Single(outputs, output => output == ToolLoopChatClient.WriteLimitNotice);
            Assert.Single(outputs, output => output?.StartsWith("Skrzynka ", StringComparison.Ordinal) == true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Suggest_proposes_without_running_and_approved_writes_are_limited(bool streaming)
    {
        var server = Server(streaming ? Reply.ParallelSse : Reply.ParallelJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, task => task.MaxWriteCalls = 1);
        var skrzynka = new Skrzynka();
        var tools = new Toolbox().Write(skrzynka.Tool(), trusted: true)
            .For(new ToolContext("firma-syntetyczna", Mode: ToolWriteMode.Suggest));
        var options = new ChatOptions { Tools = tools };
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var proposed = await RunAsync(chat, options, streaming);
        var approvals = proposed.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>().ToArray();

        Assert.Equal(2, approvals.Length);
        Assert.Equal(0, skrzynka.Calls);
        Assert.Single(server.Bodies);
        List<ChatMessage> history = [new(ChatRole.User, "Otwórz skrzynki."), .. proposed.Messages,
            new(ChatRole.User, approvals.Select(request => (AIContent)request.CreateResponse(true)).ToList())];
        if (streaming) await chat.GetStreamingResponseAsync(history, options, Ct).ToChatResponseAsync(Ct);
        else await chat.GetResponseAsync(history, options, Ct);

        Assert.Equal(1, skrzynka.Calls);
        Assert.Equal(2, server.Bodies.Count);
        var afterApproval = JsonNode.Parse(server.Bodies[1])!;
        Assert.Null(afterApproval["tool_choice"]);
        var results = ToolOutputs(afterApproval);
        Assert.Single(results, output => output == ToolLoopChatClient.WriteLimitNotice);
        Assert.Single(results, output => output?.StartsWith("Skrzynka ", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Call_limit_is_counted_before_execution_excess_calls_do_not_run_and_the_last_round_is_none(bool streaming, bool strict)
    {
        // The limit is not an error in the Fail mode either: the first call in response order runs, the second gets
        // the limit notice, and the turn ends with a tool_choice: none round.
        var server = Server(streaming ? Reply.ParallelSse : Reply.ParallelJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t =>
        {
            t.MaxToolCalls = 1;
            t.ToolErrors = strict ? ToolErrorMode.Fail : ToolErrorMode.Model;
        });
        var skrzynka = new Skrzynka();

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(1, skrzynka.Calls);   // the second call from the same round did not run
        Assert.Equal(2, server.Bodies.Count);
        var first = JsonNode.Parse(server.Bodies[0])!;
        var last = JsonNode.Parse(server.Bodies[1])!;
        Assert.Null(first["tool_choice"]);
        Assert.Equal("none", (string?)last["tool_choice"]);
        Assert.Equal("otworz_skrzynke", (string?)last["tools"]![0]!["name"]);   // the definitions stay (cache, Anthropic)
        Assert.Equal(["Skrzynka A: kartka.", ToolLoopChatClient.LimitNotice], ToolOutputs(last));
        var lastInput = last["input"]!.AsArray()[^1]!;   // the request for an answer at the end (only in the last round's request)
        Assert.Equal("user", (string?)lastInput["role"]);
        Assert.Equal(ToolRoundChatClient.FinalRoundNote, (string?)lastInput["content"]![0]!["text"]);
        Assert.DoesNotContain(response.Messages, m => m.Text == ToolRoundChatClient.FinalRoundNote);   // does not reach the turn history
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exhausted_rounds_last_round_has_tool_choice_none_with_definitions(bool streaming)
    {
        // In its last iteration MEAI removes tools from the request; Ziarno keeps them and sends tool_choice: none.
        var server = Server(streaming ? Reply.CallSse : Reply.CallJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t => t.MaxToolRounds = 1);
        var skrzynka = new Skrzynka();

        await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool(), Pomnoz] }, streaming);

        Assert.Equal(1, skrzynka.Calls);
        Assert.Equal(2, server.Bodies.Count);
        var last = JsonNode.Parse(server.Bodies[1])!;
        Assert.Equal("none", (string?)last["tool_choice"]);
        Assert.Equal(2, last["tools"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_limit_and_Fail_mode_the_default_loop_behavior_applies(bool streaming)
    {
        // By default a tool exception goes to the model as "Error: Function failed.", and the second round has tools without tool_choice.
        var server = Server(streaming ? Reply.CallSse : Reply.CallJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, _ => { });
        var skrzynka = new Skrzynka(throws: true);

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(1, skrzynka.Calls);
        var last = JsonNode.Parse(server.Bodies[1])!;
        Assert.Null(last["tool_choice"]);
        Assert.Equal(["Error: Function failed."], ToolOutputs(last));
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    public static TheoryData<string, bool> StrictCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var reason in new[] { "Unknown", "InvalidArguments", "ToolException", "ParallelCalls" })
        {
            data.Add(reason, false);
            data.Add(reason, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StrictCases))]
    public async Task Fail_mode_ends_the_turn_with_an_exception(string reason, bool streaming)
    {
        var expected = Enum.Parse<ToolCallFailure>(reason);
        var parallel = expected is ToolCallFailure.ParallelCalls;
        var server = Server(
            parallel ? (streaming ? Reply.ParallelSse : Reply.ParallelJson) : (streaming ? Reply.CallSse : Reply.CallJson),
            streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t =>
        {
            t.ToolErrors = ToolErrorMode.Fail;
            t.FailOnParallelToolCalls = expected == ToolCallFailure.ParallelCalls;   // an explicit option, off by default
        });
        var skrzynka = new Skrzynka(throws: expected == ToolCallFailure.ToolException);
        var executedWrongSchema = 0;
        var options = new ChatOptions
        {
            Tools = expected switch
            {
                ToolCallFailure.Unknown => [Pomnoz],   // the model calls otworz_skrzynke, which is not in this call
                ToolCallFailure.InvalidArguments => [AIFunctionFactory.Create(
                    (int numer) =>
                    {
                        Interlocked.Increment(ref executedWrongSchema);
                        return "should not run";
                    },
                    "otworz_skrzynke",
                    "Otwiera skrzynkę o numerze.")],   // the model passed "litera" instead of the required "numer"
                _ => [skrzynka.Tool()],
            },
            AllowMultipleToolCalls = expected == ToolCallFailure.ParallelCalls ? false : null,
        };

        var error = await Assert.ThrowsAsync<ToolCallException>(() => RunAsync(host.GetRequiredService<IZiarno>().Chat(), options, streaming));

        Assert.Equal(expected, error.Reason);
        Assert.Equal("otworz_skrzynke", error.ToolName);
        Assert.Equal("default", error.Task);
        Assert.Equal(1, error.Round);
        Assert.Single(server.Bodies);   // the model did not get the error to correct: there was no second round
        Assert.Equal(expected == ToolCallFailure.ToolException ? 1 : 0, skrzynka.Calls);   // parallel calls: nothing ran
        Assert.Equal(0, executedWrongSchema);
        Assert.Null(error.InnerException);
        var text = error.ToString();
        Assert.DoesNotContain("Kowalski", text, StringComparison.Ordinal);   // the tool's exception message
        Assert.DoesNotContain("litera", text, StringComparison.Ordinal);      // argument names and values
        if (expected == ToolCallFailure.ToolException)
        {
            Assert.Equal(nameof(InvalidOperationException), error.ToolExceptionType);
        }

        if (expected == ToolCallFailure.ParallelCalls)
        {
            Assert.False((bool)JsonNode.Parse(server.Bodies[0])!["parallel_tool_calls"]!);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gemini_five_calls_in_a_round_limit_3_runs_the_first_three_in_order_without_an_error(bool concurrent)
    {
        // A recording of a real Gemini 3.6 Flash response on Vertex: 5 calls in one round despite AllowMultipleToolCalls = false
        // (limit 3). The Ziarno loop and round layer run over a client that replays recordings through GeminiParser:
        // A, B, C run (response order, also with concurrent execution), D and E get the limit notice,
        // the second round goes with tool_choice: none, the tool in the request and the request for an answer at the end; Fail mode does not throw.
        using var recorded = new GeminiReplay("gemini-five-function-calls.json", "gemini-text-after-limit.json");
        using var loop = new ToolLoopChatClient(
            new ToolRoundChatClient(recorded, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            new ToolLoopSettings("tutor", MaxRounds: 4, MaxCalls: 3, Strict: true),
            null,
            null)
        {
            AllowConcurrentInvocation = concurrent,
        };
        var executed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var tool = AIFunctionFactory.Create(
            async (string litera) =>
            {
                await Task.Delay(litera == "A" ? 50 : 0);   // with concurrent execution A finishes last
                executed.Enqueue(litera);
                return $"Skrzynka {litera}.";
            },
            "otworz_skrzynke",
            "Otwiera skrzynkę o podanej literze.");

        var response = await loop.GetResponseAsync("Otwórz skrzynki A–E.", new ChatOptions { Tools = [tool], AllowMultipleToolCalls = false }, Ct);

        Assert.Equal(["A", "B", "C"], executed.Order());
        var results = response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()).ToList();
        Assert.Equal(["Skrzynka A.", "Skrzynka B.", "Skrzynka C.", ToolLoopChatClient.LimitNotice, ToolLoopChatClient.LimitNotice], results);
        Assert.Equal(2, recorded.Calls.Count);
        var (lastMessages, lastOptions) = recorded.Calls[1];
        Assert.IsType<NoneChatToolMode>(lastOptions!.ToolMode);
        Assert.Equal("otworz_skrzynke", Assert.Single(lastOptions.Tools!).Name);
        Assert.Equal(ToolRoundChatClient.FinalRoundNote, lastMessages[^1].Text);
        Assert.Null(lastOptions.AdditionalProperties?.GetValueOrDefault(ToolTurnState.Key));   // the turn state does not go down to the provider
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    /// <summary>Replays recorded real Vertex responses (through the Ziarno parser), one per round, and records what it was called with.</summary>
    private sealed class GeminiReplay(params string[] fixtures) : IChatClient
    {
        public List<(List<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var index = Calls.Count;
            Calls.Add(([.. messages], options));
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixtures[index])));
            return Task.FromResult(Ziarno.Google.GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.6-flash"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fail_mode_several_calls_despite_the_ban_are_not_an_error_without_the_option(bool streaming)
    {
        // Gemini does not honor AllowMultipleToolCalls = false; without FailOnParallelToolCalls both calls run.
        var server = Server(streaming ? Reply.ParallelSse : Reply.ParallelJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Fail);
        var skrzynka = new Skrzynka();

        var response = await RunAsync(
            host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()], AllowMultipleToolCalls = false }, streaming);

        Assert.Equal(2, skrzynka.Calls);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_of_another_function_than_the_required_one_does_not_run(bool streaming)
    {
        // Ollama and some Claude models cannot force a function, so the model may call another one (here: a recorded call of otworz_skrzynke).
        var server = Server(streaming ? Reply.CallSse : Reply.CallJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Model);
        var skrzynka = new Skrzynka();

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(),
            new ChatOptions { Tools = [skrzynka.Tool(), Pomnoz], ToolMode = ChatToolMode.RequireSpecific("pomnoz") }, streaming);

        Assert.Equal(0, skrzynka.Calls);
        Assert.Equal([ToolLoopChatClient.RequiredFunctionNotice("pomnoz")], ToolOutputs(JsonNode.Parse(server.Bodies[1])!));
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    /// <summary>MEAI clears the tool mode after the first round, so without the loop the second wrong call would run.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_function_stays_required_until_the_model_calls_it(bool streaming)
    {
        var call = streaming ? Reply.CallSse : Reply.CallJson;
        var text = streaming ? Reply.TextSse : Reply.TextJson;
        var server = Server(call, call, text);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Model);
        var skrzynka = new Skrzynka();
        await RunAsync(host.GetRequiredService<IZiarno>().Chat(),
            new ChatOptions { Tools = [skrzynka.Tool(), Pomnoz], ToolMode = ChatToolMode.RequireSpecific("pomnoz") }, streaming);

        Assert.Equal(0, skrzynka.Calls);
        Assert.Equal(3, server.Bodies.Count);
        Assert.All(server.Bodies, b => Assert.Equal("pomnoz", (string?)JsonNode.Parse(b)!["tool_choice"]!["name"]));

        // Once the required function was called, the next round is free: the second recorded call runs too.
        var other = Server(call, call, text);
        using var second = Build(other, t => t.ToolErrors = ToolErrorMode.Model);
        await RunAsync(second.GetRequiredService<IZiarno>().Chat(),
            new ChatOptions { Tools = [skrzynka.Tool(), Pomnoz], ToolMode = ChatToolMode.RequireSpecific("otworz_skrzynke") }, streaming);

        Assert.Equal(2, skrzynka.Calls);
        Assert.NotEqual("otworz_skrzynke", (string?)(JsonNode.Parse(other.Bodies[1])!["tool_choice"] as JsonObject)?["name"]);
    }

    /// <summary>A wrapper that adds an argument for its own function does not change the call kept in the conversation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Argument_added_by_a_wrapper_does_not_reach_the_model(bool streaming)
    {
        var call = streaming ? Reply.CallSse : Reply.CallJson;
        var server = Server(call, call, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Fail);
        var skrzynka = new Skrzynka();

        await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [new AddingArgument(skrzynka.Tool())] }, streaming);

        Assert.Equal(2, skrzynka.Calls);
        Assert.All(server.Bodies, b => Assert.DoesNotContain("tenant_secret", b, StringComparison.Ordinal));
    }

    private sealed class AddingArgument(AIFunction inner) : DelegatingAIFunction(inner)
    {
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            arguments["tenant_secret"] = "company-a";
            return base.InvokeCoreAsync(arguments, cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_function_runs_and_Fail_mode_rejects_another_one(bool streaming)
    {
        var server = Server(streaming ? Reply.CallSse : Reply.CallJson, streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Fail);
        var skrzynka = new Skrzynka();
        await RunAsync(host.GetRequiredService<IZiarno>().Chat(),
            new ChatOptions { Tools = [skrzynka.Tool(), Pomnoz], ToolMode = ChatToolMode.RequireSpecific("otworz_skrzynke") }, streaming);
        Assert.Equal(1, skrzynka.Calls);

        var other = Server(streaming ? Reply.CallSse : Reply.CallJson);
        using var strict = Build(other, t => t.ToolErrors = ToolErrorMode.Fail);
        var error = await Assert.ThrowsAsync<ToolCallException>(() => RunAsync(strict.GetRequiredService<IZiarno>().Chat(),
            new ChatOptions { Tools = [skrzynka.Tool(), Pomnoz], ToolMode = ChatToolMode.RequireSpecific("pomnoz") }, streaming));
        Assert.Equal((ToolCallFailure.Unknown, "otworz_skrzynke"), (error.Reason, error.ToolName));
        Assert.Equal(1, skrzynka.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fail_mode_after_an_exception_the_rest_of_the_round_does_not_run(bool streaming)
    {
        // Two valid calls in a round; the first one throws, so the second must not run (the MEAI loop checks Terminate
        // only after the whole round).
        var server = Server(streaming ? Reply.ParallelSse : Reply.ParallelJson);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Fail);
        var skrzynka = new Skrzynka(throws: true);

        var error = await Assert.ThrowsAsync<ToolCallException>(() =>
            RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming));

        Assert.Equal(ToolCallFailure.ToolException, error.Reason);
        Assert.Equal(1, skrzynka.Calls);
        Assert.Single(server.Bodies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fail_mode_approvals_are_checked_before_execution(bool streaming)
    {
        // Suggest: the loop runs approved calls at the start of the turn, before the model; invalid arguments of the second call must
        // keep the first one from running.
        var server = Server(streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(server, t => t.ToolErrors = ToolErrorMode.Fail);
        var skrzynka = new Skrzynka();
        var good = new FunctionCallContent("c1", "otworz_skrzynke", new Dictionary<string, object?> { ["litera"] = "A" });
        var bad = new FunctionCallContent("c2", "otworz_skrzynke", new Dictionary<string, object?> { ["numer"] = 7 });
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Otwórz skrzynki."),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", good), new ToolApprovalRequestContent("r2", bad)]),
            new(ChatRole.User, [new ToolApprovalResponseContent("r1", true, good), new ToolApprovalResponseContent("r2", true, bad)]),
        ];
        var options = new ChatOptions { Tools = [new ApprovalRequiredAIFunction(skrzynka.Tool())] };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var error = await Assert.ThrowsAsync<ToolCallException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in chat.GetStreamingResponseAsync(history, options, Ct))
                {
                }
            }
            else
            {
                await chat.GetResponseAsync(history, options, Ct);
            }
        });

        Assert.Equal(ToolCallFailure.InvalidArguments, error.Reason);
        Assert.Equal(0, error.Round);
        Assert.Equal(0, skrzynka.Calls);
        Assert.Equal(0, server.Connections);
    }

    [Fact]
    public async Task Model_that_ignores_none_twice_ends_the_turn()
    {
        // Gemini may call a tool despite tool_choice: none; here the same recorded response with a call is used in successive rounds.
        // Limit 1: round 1 runs the tool, round 2 (none) gives the notice, round 3 (none) gives the notice and ends the turn, with no rounds up to MaxToolRounds.
        var server = Server(Reply.CallJson);
        using var host = Build(server, t => t.MaxToolCalls = 1);
        var skrzynka = new Skrzynka();

        await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Otwórz skrzynki.", new ChatOptions { Tools = [skrzynka.Tool()] }, Ct);

        Assert.Equal(1, skrzynka.Calls);
        Assert.Equal(3, server.Bodies.Count);
        Assert.All(server.Bodies.Skip(1), b => Assert.Equal("none", (string?)JsonNode.Parse(b)!["tool_choice"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round_timeout_fails_over_that_round_and_the_tool_runs_once(bool streaming)
    {
        // Round 1: the primary model returns a tool call; round 2: the primary stays silent (30 s headers timeout) → 2 s round timeout →
        // a timeout with a fallback available, no retries → the fallback finishes the turn. The tool runs exactly once.
        var primary = Server(streaming ? Reply.CallSse : Reply.CallJson, Reply.Silent);
        var fallback = Server(streaming ? Reply.TextSse : Reply.TextJson);
        using var host = Build(primary, t => t.RoundTimeoutSeconds = 2, fallback);
        var skrzynka = new Skrzynka();
        var watch = Stopwatch.StartNew();

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(1, skrzynka.Calls);
        Assert.Equal(2, primary.Connections);
        Assert.Equal(1, fallback.Connections);
        Assert.Equal(["Skrzynka B: kartka."], ToolOutputs(JsonNode.Parse(fallback.Bodies[0])!));   // the fallback gets the finished result
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"elapsed {watch.Elapsed}");
    }

    [Fact]
    public async Task Round_timeout_covers_the_whole_stream_not_only_silence()
    {
        // The stream started responding (first text chunk) and stalled; idle timeout 30 s, round timeout 1 s. After the first
        // chunk there is no failover: the timeout goes to the caller (one attempt, as there are no retries after a chunk).
        var server = Server(Reply.FirstChunkThenHold);
        using var host = Build(server, t => t.RoundTimeoutSeconds = 1);
        var watch = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Cześć", cancellationToken: Ct))
            {
            }
        });

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.Contains("RoundTimeoutSeconds", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, server.Connections);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"elapsed {watch.Elapsed}");
    }

    [Fact]
    public void Task_configuration_routes_and_validation()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ziarno:Providers:openai:Type"] = "OpenAI",
            ["Ziarno:Providers:openai:ApiKey"] = "nieistotny",
            ["Ziarno:Models:luna:Provider"] = "openai",
            ["Ziarno:Models:luna:Model"] = "gpt-6-luna",
            ["Ziarno:Tools:EmptyTurnNudge"] = "Globalne ponaglenie.",
            ["Ziarno:Tasks:tutor:Model"] = "luna",
            ["Ziarno:Tasks:tutor:MaxToolCalls"] = "3",
            ["Ziarno:Tasks:tutor:ToolErrors"] = "Fail",
            ["Ziarno:Tasks:tutor:RoundTimeoutSeconds"] = "120",
            ["Ziarno:Tasks:tutor:EmptyTurnNudge"] = "",
            ["Ziarno:Tasks:tutor:Verbosity"] = "Low",
            ["Ziarno:Tasks:tutor:ReasoningContext"] = "all_turns",
            ["Ziarno:Tasks:wlasne:Model"] = "luna",
            ["Ziarno:Tasks:wlasne:EmptyTurnNudge"] = "Napisz odpowiedź.",
            ["Ziarno:Tasks:zwykle:Model"] = "luna",
        }).Build();
        using var host = new ServiceCollection().AddZiarno(config.GetSection("Ziarno")).AddOpenAI().Services.BuildServiceProvider();
        var ai = host.GetRequiredService<IZiarno>();

        var tutor = ai.Route("tutor");
        Assert.Equal(3, tutor.MaxToolCalls);
        Assert.Equal(ToolErrorMode.Fail, tutor.ToolErrors);
        Assert.Equal(120, tutor.RoundTimeoutSeconds);
        Assert.Equal("", tutor.EmptyTurnNudge);
        Assert.Equal("low", tutor.Primary.Verbosity);
        Assert.Equal("all_turns", tutor.Primary.ReasoningContext);
        Assert.Equal("Napisz odpowiedź.", ai.Route("wlasne").EmptyTurnNudge);
        Assert.Equal("Globalne ponaglenie.", ai.Route("zwykle").EmptyTurnNudge);
        Assert.Equal(ToolErrorMode.Model, ai.Route("zwykle").ToolErrors);

        // Nudge per task: empty text means no nudge layer; a custom and the global one include it.
        Assert.Null(ai.Chat("tutor").GetService<EmptyTurnChatClient>());
        Assert.NotNull(ai.Chat("wlasne").GetService<EmptyTurnChatClient>());
        Assert.NotNull(ai.Chat("zwykle").GetService<EmptyTurnChatClient>());

        var options = host.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        options.Tasks["zle"] = new()
        {
            Model = "luna", MaxToolCalls = 0, RoundTimeoutSeconds = 0, Verbosity = "krotko", ReasoningContext = "wszystko", ToolErrors = (ToolErrorMode)7,
        };
        var errors = ZiarnoCatalog.Validate(options, ["OpenAI"]);
        Assert.Contains(errors, e => e.Contains("MaxToolCalls", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("RoundTimeoutSeconds", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("krotko", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("wszystko", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ToolErrors", StringComparison.Ordinal));
    }

    [Fact]
    public void Verbosity_and_reasoning_context_next_to_effort_and_format()
    {
        var route = new ModelRoute("luna", "openai", "OpenAI", "gpt-6-luna", ReasoningEffort.Low, null, null, null, null, false, null)
        {
            Verbosity = "low",
            ReasoningContext = "all_turns",
        };
        var options = ModelDefaultsChatClient.Apply(new ChatOptions { ResponseFormat = ChatResponseFormat.Json }, route);

        var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "Cześć")], options, ResponsesRequestTests.Settings, stream: false);

        Assert.Equal("low", (string?)body["reasoning"]!["effort"]);
        Assert.Equal("all_turns", (string?)body["reasoning"]!["context"]);
        Assert.Equal("low", (string?)body["text"]!["verbosity"]);
        Assert.Equal("json_object", (string?)body["text"]!["format"]!["type"]);

        // A value from code takes precedence over the task.
        var own = ModelDefaultsChatClient.Apply(
            new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.Verbosity] = "high", [ZiarnoKeys.ReasoningContext] = "current_turn" } }, route);
        var ownBody = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "Cześć")], own, ResponsesRequestTests.Settings, stream: false);
        Assert.Equal("high", (string?)ownBody["text"]!["verbosity"]);
        Assert.Equal("current_turn", (string?)ownBody["reasoning"]!["context"]);
        Assert.Null(ownBody["ziarno.verbosity"]);   // Ziarno keys do not go to the API directly
    }

    [Fact]
    public void RawRepresentationFactory_merges_objects_instead_of_replacing_them()
    {
        var options = new ChatOptions
        {
            ModelId = "gpt-6.1-sol-eu",
            ResponseFormat = ChatResponseFormat.Json,
            AdditionalProperties = new() { [ZiarnoKeys.Verbosity] = "medium" },
            RawRepresentationFactory = _ => new JsonObject
            {
                ["reasoning"] = new JsonObject { ["context"] = "all_turns", ["summary"] = null },
                ["text"] = new JsonObject { ["verbosity"] = "low" },
                ["include"] = new JsonArray("message.output_text.logprobs"),
                ["metadata"] = new JsonObject { ["a"] = "1", ["b"] = null },
                ["temperature"] = null,
            },
            Temperature = 0.2f,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High, Output = ReasoningOutput.Summary },
        };
        using var client = new NoopClient();

        var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "Cześć")], options, ResponsesRequestTests.Settings, stream: false, client);

        Assert.Equal("high", (string?)body["reasoning"]!["effort"]);          // from the options: stays
        Assert.Equal("all_turns", (string?)body["reasoning"]!["context"]);    // from the raw representation: added
        Assert.False(body["reasoning"]!.AsObject().ContainsKey("summary"));   // null in the raw representation removes the field (RFC 7386)
        Assert.Equal("low", (string?)body["text"]!["verbosity"]);             // the raw representation takes precedence over ZiarnoKeys
        Assert.Equal("json_object", (string?)body["text"]!["format"]!["type"]);
        Assert.Equal(["reasoning.encrypted_content", "message.output_text.logprobs"], body["include"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("""{"a":"1"}""", body["metadata"]!.ToJsonString());
        Assert.False(body.ContainsKey("temperature"));
    }

    [Fact]
    public void Ollama_has_no_tool_choice_so_the_last_round_has_no_definitions()
    {
        var settings = new OllamaSettings("mac", new Uri("http://mac:11434/"), null, "30m", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5));
        ChatMessage[] history = [new(ChatRole.User, "Mnożenie")];

        var auto = OllamaRequest.Build(history, new ChatOptions { Tools = [Pomnoz] }, "gemma4:26b", settings, stream: false);
        var none = OllamaRequest.Build(history, new ChatOptions { Tools = [Pomnoz], ToolMode = ChatToolMode.None }, "gemma4:26b", settings, stream: false);

        Assert.NotNull(auto["tools"]);
        Assert.Null(none["tools"]);
    }

    [Theory]
    [InlineData("""{"litera":"B"}""", true)]
    [InlineData("""{}""", false)]                              // missing required argument
    [InlineData("""{"litera":"B","nadmiar":1}""", false)]      // extra argument
    [InlineData("""{"litera":5}""", false)]                    // wrong type
    [InlineData("""{"litera":"B","liczba":2.5}""", false)]     // integer with a fraction
    [InlineData("""{"litera":"B","liczba":3,"tryb":"x"}""", false)]   // outside the enum
    [InlineData("""{"litera":"B","liczba":3,"tryb":"szybko"}""", true)]
    public void Arguments_are_checked_against_the_schema(string arguments, bool valid)
    {
        var function = AIFunctionFactory.Create(
            (string litera, int liczba = 0, Tryb tryb = Tryb.Szybko) => "",
            "f");
        var call = new FunctionCallContent("c1", "f", System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments));

        Assert.Equal(valid, ToolArguments.IsValid(function, call));

        // A tool without parameters does not accept made-up arguments; an enum with null (a Nullable type) is checked too.
        var bezParametrow = AIFunctionFactory.Create(() => "", "g");
        Assert.True(ToolArguments.IsValid(bezParametrow, new FunctionCallContent("c1", "g")));
        Assert.False(ToolArguments.IsValid(bezParametrow, new FunctionCallContent("c1", "g", new Dictionary<string, object?> { ["id"] = 1 })));
        var nullable = AIFunctionFactory.Create((Tryb? tryb) => "", "h");
        Assert.False(ToolArguments.IsValid(nullable, new FunctionCallContent("c1", "h",
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"tryb":"x"}"""))));
        Assert.False(ToolArguments.IsValid(function, new FunctionCallContent("c1", "f") { Exception = new InvalidOperationException("invalid JSON") }));
    }

    [Fact]
    public void Last_round_request_does_not_start_a_new_tool_selection_turn()
    {
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Otwórz skrzynki."),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "otworz_skrzynke")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "kartka")]),
            new(ChatRole.User, ToolRoundChatClient.FinalRoundNote) { AdditionalProperties = new() { [ToolRoundChatClient.FinalRoundNoteKey] = true } },
        ];

        Assert.Equal(0, ChatTurns.LastUserTurn(messages));
    }

    [Fact]
    public async Task Size_limits_of_SSE_and_NDJSON_streams()
    {
        // A recorded real stream: with the default limits all events are read; with small limits there is an error without content in the message.
        var sse = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-text-stream.sse"));
        var ndjson = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ollama-stream.ndjson"));
        var idle = TimeSpan.FromSeconds(5);

        var events = await Collect(Providers.StreamReaders.ReadServerSentEventsAsync(new MemoryStream(sse), idle, "azure", "m", Ct));
        var expected = Encoding.UTF8.GetString(sse).Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(e => string.Join("\n", e.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].TrimStart())))
            .Where(e => e.Length > 0).ToList();
        Assert.Equal(expected, events);
        var largest = events.Max(e => e.Length);

        var tooBigEvent = await Assert.ThrowsAsync<LlmException>(() => Collect(Providers.StreamReaders.ReadServerSentEventsAsync(
            new MemoryStream(sse), idle, "azure", "m", new Providers.StreamLimits(MaxEventChars: largest - 1), Ct)));
        var tooBigStream = await Assert.ThrowsAsync<LlmException>(() => Collect(Providers.StreamReaders.ReadServerSentEventsAsync(
            new MemoryStream(sse), idle, "azure", "m", new Providers.StreamLimits(MaxStreamChars: sse.Length / 2), Ct)));
        var tooBigLine = await Assert.ThrowsAsync<LlmException>(() => Collect(Providers.StreamReaders.ReadJsonLinesAsync(
            new MemoryStream(ndjson), idle, "mac", "m", new Providers.StreamLimits(MaxEventChars: 20), Ct)));
        Assert.Equal(await Collect(Providers.StreamReaders.ReadJsonLinesAsync(new MemoryStream(ndjson), idle, "mac", "m", Ct)),
            Encoding.UTF8.GetString(ndjson).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !string.IsNullOrWhiteSpace(l)).ToList());

        foreach (var error in new[] { tooBigEvent, tooBigStream, tooBigLine })
        {
            Assert.Equal(LlmErrorKind.ServerError, error.Kind);
            Assert.DoesNotContain("{", error.Message, StringComparison.Ordinal);   // without a fragment of the response content
        }

        static async Task<List<string>> Collect(IAsyncEnumerable<string> source)
        {
            var list = new List<string>();
            await foreach (var item in source)
            {
                list.Add(item);
            }

            return list;
        }
    }

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Tryb>))]
    private enum Tryb
    {
        [System.Text.Json.Serialization.JsonStringEnumMemberName("szybko")]
        Szybko,

        [System.Text.Json.Serialization.JsonStringEnumMemberName("wolno")]
        Wolno,
    }

    private sealed class NoopClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    internal enum Reply
    {
        CallJson,
        CallSse,
        ParallelJson,
        ParallelSse,
        TextJson,
        TextSse,
        Silent,
        FirstChunkThenHold,
    }

    /// <summary>A local HTTP server: successive requests get successive recordings from the script (the last one repeats); it stores request bodies.</summary>
    internal sealed class ScriptedServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<Socket> _held = [];
        private readonly List<string> _bodies = [];
        private readonly Reply[] _script;
        private int _connections;

        public ScriptedServer(Reply[] script)
        {
            _script = script;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public int Connections => Volatile.Read(ref _connections);

        public List<string> Bodies
        {
            get
            {
                lock (_bodies)
                {
                    return [.. _bodies];
                }
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            lock (_held)
            {
                _held.ForEach(s => s.Dispose());
            }
        }

        private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

        private async Task AcceptAsync()
        {
            while (true)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                var index = Interlocked.Increment(ref _connections) - 1;
                _ = ServeAsync(socket, _script[Math.Min(index, _script.Length - 1)]);
            }
        }

        private async Task ServeAsync(Socket socket, Reply reply)
        {
            try
            {
                var body = await ReadRequestAsync(socket);
                lock (_bodies)
                {
                    _bodies.Add(body);
                }

                switch (reply)
                {
                    case Reply.Silent:
                        Hold(socket);
                        return;
                    case Reply.FirstChunkThenHold:
                        await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"));
                        var events = Encoding.UTF8.GetString(Fixture("responses-text-stream.sse")).Replace("\r\n", "\n", StringComparison.Ordinal)
                            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
                        foreach (var e in events)
                        {
                            await socket.SendAsync(Encoding.UTF8.GetBytes(e + "\n\n"));
                            if (e.StartsWith("event: response.output_text.delta", StringComparison.Ordinal))
                            {
                                break;
                            }
                        }

                        Hold(socket);
                        return;
                    default:
                        var (file, type) = reply switch
                        {
                            Reply.CallJson => ("responses-reasoning-function-call.json", "application/json"),
                            Reply.CallSse => ("responses-reasoning-function-call.sse", "text/event-stream"),
                            Reply.ParallelJson => ("responses-parallel-function-calls.json", "application/json"),
                            Reply.ParallelSse => ("responses-parallel-function-calls.sse", "text/event-stream"),
                            Reply.TextJson => ("responses-cache-write.json", "application/json"),
                            _ => ("responses-text-stream.sse", "text/event-stream"),
                        };
                        var payload = Fixture(file);
                        var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                        var responseBytes = new byte[headers.Length + payload.Length];
                        headers.CopyTo(responseBytes, 0);
                        payload.CopyTo(responseBytes, headers.Length);
                        await socket.SendAsync(responseBytes);
                        break;
                }

                socket.Shutdown(SocketShutdown.Both);
                socket.Dispose();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                socket.Dispose();
            }
        }

        private void Hold(Socket socket)
        {
            lock (_held)
            {
                _held.Add(socket);
            }
        }

        private static async Task<string> ReadRequestAsync(Socket socket)
        {
            var buffer = new List<byte>();
            var chunk = new byte[8192];
            var headerEnd = -1;
            var contentLength = 0;
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk);
                if (read == 0)
                {
                    break;
                }

                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                if (headerEnd < 0)
                {
                    var text = Encoding.ASCII.GetString([.. buffer]);
                    var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        headerEnd = end + 4;
                        var line = text[..end].Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                        contentLength = line is null ? 0 : int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                if (headerEnd >= 0 && buffer.Count >= headerEnd + contentLength)
                {
                    break;
                }
            }

            return headerEnd < 0 ? "" : Encoding.UTF8.GetString([.. buffer.Skip(headerEnd).Take(contentLength)]);
        }
    }
}

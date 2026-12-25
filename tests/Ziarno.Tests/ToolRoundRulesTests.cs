using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Ziarno.Providers;
using Ziarno.Tools;
using static Ziarno.Tests.ScriptedRounds;

namespace Ziarno.Tests;

/// <summary>
/// What the tool loop does with calls that must not run: a round in which calls are forbidden, marks of one round, a cancelled turn, an unloaded
/// tool, a stream that ends badly. The contents come from a scripted client, because only the loop is tested; the loop is the real one of MEAI.
/// </summary>
public sealed class ToolRoundRulesTests
{
    [Theory]
    [InlineData("info")]
    [InlineData("bad")]
    [InlineData("blank")]
    [InlineData("null")]
    public async Task A_protected_read_checks_the_call_before_restoring_values(string form)
    {
        using var payer = new ZiarnoContext("company", "user") { Scope = "case" }.Use();
        using var actor = new Ziarno.Audit.AiAuditContext("company", "user", "case") { Role = "buyer" }.Use();
        using var operation = AiOperationScope.Begin("read");
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Transport.LiteLlmOnlyEndpoint = "http://127.0.0.1:1/";
            o.Transport.LiteLlmDataClasses = new()
            {
                Classes = ["local"],
                LocalClasses = ["local"],
                LocalApiKey = "unused-local",
                Deployments = [new()
                {
                    Pin = new() { Alias = "read", DeploymentId = "read-1", UpstreamModel = "read",
                        ModelRevision = "r1", ConfigurationRevision = "v1", GatewayVersion = "1.112.2" },
                    ApiBase = "http://127.0.0.1:1/v1", Zone = LiteLlmDataZone.Local, Classes = ["local"],
                }],
            };
            o.Providers["local"] = new() { Type = "OpenAICompatible", Endpoint = "http://127.0.0.1:1/v1", ApiKey = "unused" };
            o.Models["task"] = new() { Provider = "local", Model = "read" };
            o.Tasks["classification"] = new() { Model = "task" };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        using var map = new AiPseudonymizationSession();
        var classifier = new AiContentClassifier(host.GetRequiredService<IZiarno>(), new());
        var marker = map.Protect("address", "reader@example.org");
        var prompt = "Read the contact for " + marker;
        var classification = await map.ClassifyAsync(classifier, "local", prompt, Ct);
        Assert.Equal("declared", classification.Reason);

        var audit = new Audit();
        var read = AIFunctionFactory.Create((string? address = null) =>
        {
            _ran.Add(address ?? "omitted");
            return address;
        }, "contact");
        var tool = Assert.Single(new Toolbox().Read(read, trusted: true).For(new ToolContext("company", "user"), audit).OfType<AIFunction>());
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"address":{"type":"string"}},"additionalProperties":false}""");
        var declaration = AIFunctionFactory.CreateDeclaration("contact", "Read a contact.", schema.RootElement);
        using var bound = map.UseForRequest(classification, prompt, declaration, tool);
        var json = JsonSerializer.Serialize(new { address = marker });
        var call = ZiarnoJson.CreateFunctionCall("id", "contact", form switch
        {
            "info" => json,
            "bad" => "{",
            "blank" => " ",
            _ => "null",
        });
        if (form == "info") call.InformationalOnly = true;
        var fields = new Dictionary<string, AiPseudonymizationField> { ["/address"] = new("address", "Email") };

        await Assert.ThrowsAsync<LlmException>(() => map.InvokeReadToolAsync(tool, call,
            form == "info" ? fields : new Dictionary<string, AiPseudonymizationField>(), Ct).AsTask());
        Assert.Empty(_ran);
        Assert.Empty(audit.Records);

        await map.InvokeReadToolAsync(tool, ZiarnoJson.CreateFunctionCall("id", "contact", json), fields, Ct);
        Assert.Equal(["reader@example.org"], _ran);
        var saved = Assert.Single(audit.Records);
        Assert.DoesNotContain("reader@example.org", saved.Arguments, StringComparison.Ordinal);
        Assert.Contains(marker, saved.Arguments, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("early")]
    [InlineData("late")]
    [InlineData("audit")]
    public async Task Cancellation_while_waiting_for_external_authorization_never_enters_the_tool(string phase)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var payer = new ZiarnoContext("company", "user") { Scope = "case" }.Use();
        using var actor = new Ziarno.Audit.AiAuditContext("company", "user", "case") { Role = "buyer" }.Use();
        using var operation = AiOperationScope.Begin("analysis");
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var box = new Toolbox().Read(Tool("registry"));
        box.SealCatalog(new Dictionary<string, Uri> { ["registry"] = new("https://registry.example/") }, (_, _, _, _) =>
        {
            if (phase == "audit") return ValueTask.FromResult(false);
            reached.TrySetResult();
            if (phase == "late")
            {
                stop.Cancel();
                return ValueTask.FromResult(true);
            }

            return new ValueTask<bool>(gate.Task);
        });
        var audit = new HeldDenial(reached, gate.Task);
        var tool = Assert.Single(box.For(new ToolContext("company", "user"), audit).OfType<AIFunction>());
        var call = tool.InvokeAsync(new AIFunctionArguments(), stop.Token).AsTask();
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(3), Ct));
        }
        finally
        {
            gate.TrySetResult(true);
        }

        Assert.Empty(_ran);
        if (phase == "audit") await audit.Saved.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private sealed class HeldDenial(TaskCompletionSource reached, Task release) : IToolAuditSink
    {
        public TaskCompletionSource Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            if (record.Error != "external_tool_access_denied") return;
            reached.TrySetResult();
            await release;
            Saved.TrySetResult();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<string> _ran = [];

    private AIFunction Tool(string name, Action? run = null) => AIFunctionFactory.Create(() =>
    {
        lock (_ran)
        {
            _ran.Add(name);
        }

        run?.Invoke();
        return "done";
    }, name);

    private static AIContent[] Text() => [new TextContent("Answer.")];

    private static IEnumerable<T> Contents<T>(ChatResponse response) => response.Messages.SelectMany(m => m.Contents).OfType<T>();

    // ---------- rounds in which calls are forbidden ----------

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Call_despite_ToolMode_None_does_not_run_and_asks_for_no_approval(bool streaming, bool approval)
    {
        var rounds = new ScriptedRounds(() => [Call("delete", "c1")], Text);
        AITool tool = approval ? new ApprovalRequiredAIFunction(Tool("delete")) : Tool("delete");

        var response = await RunAsync(rounds.Loop(), new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.None }, streaming);

        Assert.Empty(_ran);
        Assert.Equal(1, rounds.Calls);
        Assert.True(Assert.Single(Contents<FunctionCallContent>(response)).InformationalOnly);
        Assert.Empty(Contents<ToolApprovalRequestContent>(response));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Own_loop_of_the_application_gets_a_call_despite_ToolMode_None_only_as_information(bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Call("delete", "c1")]);

        var response = await RunAsync(
            rounds.Loop(), new ChatOptions { Tools = [Tool("delete").AsDeclarationOnly()], ToolMode = ChatToolMode.None }, streaming);

        Assert.True(Assert.Single(Contents<FunctionCallContent>(response)).InformationalOnly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fail_mode_treats_a_call_despite_ToolMode_None_as_a_tool_that_was_not_offered(bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Call("delete", "c1")]);

        var error = await Assert.ThrowsAsync<ToolCallException>(() => RunAsync(
            rounds.Loop(ToolErrorMode.Fail), new ChatOptions { Tools = [Tool("delete")], ToolMode = ChatToolMode.None }, streaming));

        Assert.Equal((ToolCallFailure.Unknown, "delete"), (error.Reason, error.ToolName));
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Final_round_makes_no_approval_request(bool streaming, bool besideAnOrdinaryCall)
    {
        var rounds = new ScriptedRounds(
            () => [Call("read", "c1")],
            () => besideAnOrdinaryCall ? [Call("read", "c2"), Call("delete", "c3")] : [Call("delete", "c3")]);

        var response = await RunAsync(
            rounds.Loop(maxCalls: 1), new ChatOptions { Tools = [Tool("read"), new ApprovalRequiredAIFunction(Tool("delete"))] }, streaming);

        Assert.Equal(["read"], _ran);
        Assert.Equal(2, rounds.Calls);
        Assert.Empty(Contents<ToolApprovalRequestContent>(response));
        Assert.True(Assert.Single(Contents<FunctionCallContent>(response), c => c.CallId == "c3").InformationalOnly);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Conversation_goes_on_after_a_withheld_call(bool streaming, bool saved)
    {
        var tools = new ChatOptions { Tools = [Tool("read"), new ApprovalRequiredAIFunction(Tool("delete"))] };
        List<ChatMessage> history = [new(ChatRole.User, "Delete it.")];
        var turn = await RunAsync(new ScriptedRounds(() => [Call("read", "c1")], () => [Call("read", "c2"), Call("delete", "c3")]).Loop(maxCalls: 1), tools, streaming, history);
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, "Is it deleted?"));
        if (saved)
        {
            history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        }

        var next = new ScriptedRounds(Text);
        await RunAsync(next.Loop(), tools, streaming, history);

        // Every call has exactly one result, right behind it, and the stored history itself does not change.
        var sent = next.LastRequest;
        var results = sent.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        Assert.Equal(["c1", "c2", "c3"], results.Select(r => r.CallId));
        Assert.All(results.Skip(1), r => Assert.Equal(ToolLoopChatClient.NotExecutedNotice, r.Result));
        Assert.Equal([ChatRole.Assistant, ChatRole.Tool, ChatRole.User], sent.TakeLast(3).Select(m => m.Role));
        Assert.DoesNotContain(history.SelectMany(m => m.Contents).OfType<FunctionResultContent>(), r => r.CallId == "c3");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Second_final_round_ends_the_turn_also_when_the_tool_is_unknown(bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Call("read", "c1")], () => [Call("made_up", "c2")]);

        await RunAsync(rounds.Loop(maxCalls: 1), new ChatOptions { Tools = [Tool("read")] }, streaming);

        Assert.Equal(["read"], _ran);
        Assert.Equal(3, rounds.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_round_keeps_the_notice_for_ordinary_tools(bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Call("read", "c1")], () => [Call("read", "c2")], Text);

        var response = await RunAsync(rounds.Loop(maxCalls: 1), new ChatOptions { Tools = [Tool("read"), new ApprovalRequiredAIFunction(Tool("delete"))] }, streaming);

        Assert.Equal(["read"], _ran);
        Assert.Equal("Answer.", response.Text);
        Assert.Equal(ToolLoopChatClient.LimitNotice, Assert.Single(Contents<FunctionResultContent>(response), r => r.CallId == "c2").Result?.ToString());
    }

    /// <summary>Asking the user about a call that this round does not allow would run it after a click, past the limit or the required function.</summary>
    [Theory]
    [InlineData("other_required", false)]
    [InlineData("other_required", true)]
    [InlineData("over_limit", false)]
    [InlineData("over_limit", true)]
    [InlineData("unreadable", false)]
    [InlineData("unreadable", true)]
    public async Task Call_that_is_not_allowed_asks_for_no_approval_and_the_turn_goes_on(string refusal, bool streaming)
    {
        var rounds = new ScriptedRounds(() =>
        {
            var call = Refused(Call("delete", "c2"), refusal);
            return refusal == "over_limit" ? [Call("read", "c1"), call] : [call];
        }, Text);
        var options = new ChatOptions
        {
            Tools = [Tool("read"), new ApprovalRequiredAIFunction(Tool("delete"))],
            ToolMode = refusal == "other_required" ? ChatToolMode.RequireSpecific("read") : null,
        };

        var response = await RunAsync(rounds.Loop(maxCalls: refusal == "over_limit" ? 1 : null), options, streaming);

        Assert.Equal(refusal == "over_limit" ? ["read"] : [], _ran);
        Assert.Empty(Contents<ToolApprovalRequestContent>(response));
        Assert.Equal("Answer.", response.Text);
        Assert.Equal(refusal switch
        {
            "other_required" => ToolLoopChatClient.RequiredFunctionNotice("read"),
            "over_limit" => ToolLoopChatClient.LimitNotice,
            _ => ToolLoopChatClient.InvalidArgumentsNotice,
        }, Assert.Single(Contents<FunctionResultContent>(response), r => r.CallId == "c2").Result?.ToString());
    }

    /// <summary>The approved call would be refused in the next turn anyway, so the question to the user would lead nowhere.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_with_a_misspelled_argument_asks_for_no_approval(bool streaming)
    {
        var delete = AIFunctionFactory.Create((string? filter = null) => { _ran.Add("delete"); return "done"; }, "delete");
        var rounds = new ScriptedRounds(() => [new FunctionCallContent("c1", "delete", new Dictionary<string, object?> { ["fitler"] = "old" })], Text);

        var response = await RunAsync(rounds.Loop(), new ChatOptions { Tools = [new ApprovalRequiredAIFunction(delete)] }, streaming);

        Assert.Empty(_ran);
        Assert.Empty(Contents<ToolApprovalRequestContent>(response));
        Assert.Equal(ToolLoopChatClient.UnknownArgumentsNotice("filter", null), Assert.Single(Contents<FunctionResultContent>(response)).Result?.ToString());
    }

    /// <summary>A tool without approval has an allowed and a refused call, next to a refused call of a tool that needs approval.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Allowed_call_runs_although_another_call_of_the_same_tool_is_refused(bool streaming)
    {
        var rounds = new ScriptedRounds(
            () => [Call("read", "c1"), Refused(Call("read", "c2"), "unreadable"), Refused(Call("delete", "c3"), "unreadable")], Text);

        var response = await RunAsync(rounds.Loop(), new ChatOptions { Tools = [Tool("read"), new ApprovalRequiredAIFunction(Tool("delete"))] }, streaming);

        Assert.Equal(["read"], _ran);
        Assert.Empty(Contents<ToolApprovalRequestContent>(response));
        Assert.Equal(["done", ToolLoopChatClient.InvalidArgumentsNotice, ToolLoopChatClient.InvalidArgumentsNotice],
            Contents<FunctionResultContent>(response).OrderBy(r => r.CallId, StringComparer.Ordinal).Select(r => r.Result?.ToString()));
    }

    /// <summary>The refusal concerns one call, so the same tool still asks for approval in the next round.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tool_asks_for_approval_in_the_round_after_a_refused_call(bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Refused(Call("delete", "c1"), "unreadable")], () => [Call("delete", "c2")]);

        var response = await RunAsync(rounds.Loop(), new ChatOptions { Tools = [new ApprovalRequiredAIFunction(Tool("delete"))] }, streaming);

        Assert.Empty(_ran);
        Assert.Equal("c2", Assert.Single(Contents<ToolApprovalRequestContent>(response)).ToolCall.CallId);
    }

    [Theory]
    [InlineData("unreadable", false)]
    [InlineData("unreadable", true)]
    [InlineData("over_limit", false)]
    [InlineData("over_limit", true)]
    public async Task Only_allowed_calls_of_a_round_ask_for_approval(string refusal, bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Call("delete", "c1"), Refused(Call("delete", "c2"), refusal)], Text);
        var options = new ChatOptions { Tools = [new ApprovalRequiredAIFunction(Tool("delete"))] };
        List<ChatMessage> history = [new(ChatRole.User, "Delete both.")];

        var response = await RunAsync(rounds.Loop(maxCalls: refusal == "over_limit" ? 1 : null), options, streaming, history);

        var request = Assert.Single(Contents<ToolApprovalRequestContent>(response));
        Assert.Equal("c1", request.ToolCall.CallId);
        history.AddRange(response.Messages);
        history.Add(new(ChatRole.User, [request.CreateResponse(true)]));
        var next = new ScriptedRounds(Text);
        await RunAsync(next.Loop(), options, streaming, history);
        Assert.Equal(["delete"], _ran);
        Assert.Equal(["c1", "c2"], next.LastRequest.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).Order());
    }

    private static FunctionCallContent Refused(FunctionCallContent call, string refusal)
    {
        if (refusal == "unreadable")
        {
            (call.AdditionalProperties ??= [])[ZiarnoKeys.RawToolArguments] = "{\"x\":";
        }

        return call;
    }

    /// <summary>Some servers number the calls of every turn from the beginning, so a result can carry the identifier of a call from another turn.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Withheld_call_is_answered_although_another_turn_has_a_result_with_its_id(bool withheldFirst)
    {
        ChatMessage[] withheld = [new(ChatRole.User, "Delete it."), new(ChatRole.Assistant, [new FunctionCallContent("0", "delete") { InformationalOnly = true }])];
        ChatMessage[] done = [new(ChatRole.User, "Read it."), new(ChatRole.Assistant, [Call("read", "0")]), new(ChatRole.Tool, [new FunctionResultContent("0", "text")])];

        var sent = ToolRoundChatClient.AnswerWithheld(withheldFirst ? [.. withheld, .. done] : [.. done, .. withheld]).ToList();

        Assert.Equal(6, sent.Count);
        var at = sent.FindIndex(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.Name == "delete"));
        Assert.Equal(ToolLoopChatClient.NotExecutedNotice, Assert.IsType<FunctionResultContent>(Assert.Single(sent[at + 1].Contents)).Result);
    }

    [Fact]
    public void Call_handled_by_the_provider_or_the_loop_gets_no_second_result()
    {
        FunctionCallContent provider = new("p1", "search") { InformationalOnly = true }, loop = new("c1", "read") { InformationalOnly = true };
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Search and read."),
            new(ChatRole.Assistant, [provider, new FunctionResultContent("p1", "found"), loop]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "text")]),
            new(ChatRole.Assistant, "Done."),
        ];

        Assert.Equal(history, ToolRoundChatClient.AnswerWithheld(history));
    }

    // ---------- marks of a round ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_function_runs_in_the_next_round_under_a_repeated_call_id(bool streaming)
    {
        var rounds = new ScriptedRounds(() => [Call("other", "0")], () => [Call("wanted", "0")], Text);

        await RunAsync(rounds.Loop(), new ChatOptions { Tools = [Tool("wanted"), Tool("other")], ToolMode = ChatToolMode.RequireSpecific("wanted") }, streaming);

        Assert.Equal(["wanted"], _ran);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Calls_with_one_id_in_a_round_are_judged_one_by_one(bool streaming)
    {
        var limited = new ScriptedRounds(() => [Call("first", ""), Call("second", "")], Text);
        await RunAsync(limited.Loop(maxCalls: 1), new ChatOptions { Tools = [Tool("first"), Tool("second")] }, streaming);
        Assert.Equal(["first"], _ran);

        _ran.Clear();
        var required = new ScriptedRounds(() => [Call("wanted", ""), Call("other", "")], Text);
        await RunAsync(required.Loop(), new ChatOptions { Tools = [Tool("wanted"), Tool("other")], ToolMode = ChatToolMode.RequireSpecific("wanted") }, streaming);
        Assert.Equal(["wanted"], _ran);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_limit_covers_approvals_from_a_saved_history(bool streaming)
    {
        FunctionCallContent first = Call("delete", "c1"), second = Call("delete", "c2");
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Delete both."),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", first), new ToolApprovalRequestContent("r2", second)]),
            new(ChatRole.User, [new ToolApprovalResponseContent("r1", true, first), new ToolApprovalResponseContent("r2", true, second)]),
        ];
        // Saved and read again, so that the request and the response no longer share the call object.
        history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        var rounds = new ScriptedRounds(Text);

        var response = await RunAsync(rounds.Loop(maxCalls: 1), new ChatOptions { Tools = [new ApprovalRequiredAIFunction(Tool("delete"))] }, streaming, history);

        Assert.Equal(["delete"], _ran);
        Assert.Equal(ToolLoopChatClient.LimitNotice, Assert.Single(Contents<FunctionResultContent>(response), r => r.CallId == "c2").Result?.ToString());
    }

    /// <summary>A client under the loop may adjust the options for its model, for example one that cannot force a function.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_function_stays_required_when_the_client_changes_the_options(bool streaming)
    {
        using var client = new OptionsEditor(new ScriptedRounds(() => [Call("other", "c1")], Text), o => o.ToolMode = ChatToolMode.Auto);
        using var loop = new ToolLoopChatClient(new ToolRoundChatClient(client, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            new ToolLoopSettings("task", 10, null, Strict: false), null, null);

        await RunAsync(loop, new ChatOptions { Tools = [Tool("wanted"), Tool("other")], ToolMode = ChatToolMode.RequireSpecific("wanted") }, streaming);

        Assert.Empty(_ran);
    }

    private sealed class OptionsEditor(IChatClient inner, Action<ChatOptions> edit) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            edit(options!);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            edit(options!);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    // ---------- unloaded tools, unreadable arguments, streams ----------

    [Theory]
    [InlineData("unreadable")]
    [InlineData("other_required")]
    [InlineData("over_limit")]
    public async Task Refused_call_of_an_unloaded_tool_does_not_unlock_it(string refusal)
    {
        var session = new OnDemandToolCatalog([new ToolGroup("basic", "Reading", ["read"]), new ToolGroup("billing", "Charges", ["charge"])],
            new OnDemandToolOptions { InitialGroups = ["basic"] }).CreateSession([Tool("read"), Tool("charge")]);
        var rounds = new ScriptedRounds(
            () =>
            {
                var call = Call("charge", "c1");
                if (refusal == "unreadable")
                {
                    (call.AdditionalProperties ??= [])[ZiarnoKeys.RawToolArguments] = "{\"x\":";
                }

                return refusal == "over_limit" ? [Call("read", "c0"), Call("read", "c00"), call] : [call];
            },
            () => [Call("charge", "c2")],
            Text);
        var options = session.Apply();
        options.ToolMode = refusal == "other_required" ? ChatToolMode.RequireSpecific("read") : null;

        // With the limit the next round is already the final one, so there the offered tools are the proof.
        List<string[]> offered = [];
        using var recorder = new OptionsRecorder(rounds, o => offered.Add([.. o!.Tools!.Select(t => t.Name)]));
        using var loop = new ToolLoopChatClient(new ToolRoundChatClient(recorder, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            new ToolLoopSettings("task", 10, refusal == "over_limit" ? 2 : null, Strict: false), null, null);
        await RunAsync(loop, options, streaming: false);

        Assert.DoesNotContain("charge", _ran);
        Assert.All(offered, names => Assert.DoesNotContain("charge", names));
    }

    [Theory]
    [InlineData("not_loaded", false)]
    [InlineData("not_loaded", true)]
    [InlineData("over_limit", false)]
    [InlineData("over_limit", true)]
    [InlineData("other_required", false)]
    public async Task Refused_call_of_an_unloaded_tool_does_not_unlock_it_in_the_next_turn(string refusal, bool saved)
    {
        OnDemandToolSession Session() => new OnDemandToolCatalog([new ToolGroup("basic", "Reading", ["read"]), new ToolGroup("billing", "Charges", ["charge"])],
            new OnDemandToolOptions { InitialGroups = ["basic"] }).CreateSession([Tool("read"), Tool("charge")]);
        List<ChatMessage> history = [new(ChatRole.User, "Charge it.")];
        var options = Session().Apply();
        options.ToolMode = refusal == "other_required" ? ChatToolMode.RequireSpecific("read") : null;
        var turn = await RunAsync(
            new ScriptedRounds(() => refusal == "over_limit" ? [Call("read", "0"), Call("charge", "1")] : [Call("charge", "1")], Text).Loop(maxCalls: refusal == "over_limit" ? 1 : null),
            options, streaming: false, history);
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, "And now?"));
        if (saved)
        {
            history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        }

        Assert.DoesNotContain(Session().OfferedTools(history), t => t.Name == "charge");
        Assert.Contains(Session().OfferedTools(history), t => t.Name == "read");
        await RunAsync(new ScriptedRounds(() => [Call("charge", "1")], Text).Loop(), Session().Apply(), streaming: false, history);
        Assert.DoesNotContain("charge", _ran);

        // The same identifier in another turn, where the tool did run.
        history.AddRange([new(ChatRole.Assistant, [Call("charge", "1")]), new(ChatRole.Tool, [new FunctionResultContent("1", "done")])]);
        Assert.Contains(Session().OfferedTools(history), t => t.Name == "charge");
    }

    private static readonly ToolGroup[] EditGroups = [new("basic", "Editing", ["edit"]), new("billing", "Invoices", ["delete"])];

    private OnDemandToolSession EditSession() => new OnDemandToolCatalog(EditGroups, new OnDemandToolOptions { InitialGroups = ["basic"] })
        .CreateSession([new ApprovalRequiredAIFunction(Tool("edit")), new ApprovalRequiredAIFunction(Tool("delete"))]);

    /// <summary>One call that needs approval turns every call of the round into a request, also a call of a tool that is not loaded.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Call_of_an_unloaded_tool_asks_for_no_approval_next_to_one_that_does(bool streaming, bool saved)
    {
        List<ChatMessage> history = [new(ChatRole.User, "Edit and delete.")];

        var turn = await RunAsync(new ScriptedRounds(() => [Call("edit", "c1"), Call("delete", "c2")]).Loop(), EditSession().Apply(), streaming, history);

        Assert.Equal("c1", Assert.Single(Contents<ToolApprovalRequestContent>(turn)).ToolCall.CallId);
        Assert.Empty(_ran);
        await AssertNotLoadedAsync(history, turn, saved);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Call_of_an_unloaded_tool_despite_ToolMode_None_does_not_load_it(bool streaming, bool saved)
    {
        List<ChatMessage> history = [new(ChatRole.User, "Delete it.")];
        var options = EditSession().Apply();
        options.ToolMode = ChatToolMode.None;

        var turn = await RunAsync(new ScriptedRounds(() => [Call("edit", "c1"), Call("delete", "c2")]).Loop(), options, streaming, history);

        await AssertNotLoadedAsync(history, turn, saved);
    }

    private async Task AssertNotLoadedAsync(List<ChatMessage> history, ChatResponse turn, bool saved)
    {
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, [.. Contents<ToolApprovalRequestContent>(turn).Select(r => r.CreateResponse(false)), new TextContent("And now?")]));
        if (saved)
        {
            history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        }

        Assert.Equal(["edit"], EditSession().OfferedTools(history).Select(t => t.Name).Where(n => n is "edit" or "delete"));
        var next = await RunAsync(new ScriptedRounds(() => [Call("delete", "c3")], Text).Loop(), EditSession().Apply(), streaming: false, history);
        Assert.Empty(Contents<ToolApprovalRequestContent>(next));
        Assert.Empty(_ran);
    }

    // ---------- arguments before an approval ----------

    private static FunctionCallContent JsonCall(string name, string id, string arguments) =>
        new(id, name, JsonDocument.Parse(arguments).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone()));

    /// <summary>The approved call would fail in the reader of its arguments, so there is nothing to approve yet.</summary>
    [Theory]
    [InlineData("function", "{}", "id", false)]
    [InlineData("function", "{}", "id", true)]
    [InlineData("apply", "{}", "filter", false)]
    [InlineData("apply", """{"filter":{"who":"a"}}""", null, false)]
    [InlineData("apply", """{"filter":{"who":"a"}}""", null, true)]
    [InlineData("apply_all", """{"filters":[{"who":"a","id":1},{"who":"b"}]}""", null, false)]
    public async Task Call_that_the_reader_of_the_arguments_refuses_asks_for_no_approval(string tool, string arguments, string? missing, bool streaming)
    {
        var generated = new RequiredFieldsTools();
        var function = ReaderTool(generated, tool);
        var rounds = new ScriptedRounds(() => [JsonCall(function.Name, "c1", arguments)], Text);

        var response = await RunAsync(rounds.Loop(), new ChatOptions { Tools = [new ApprovalRequiredAIFunction(function)] }, streaming);

        Assert.Empty(Contents<ToolApprovalRequestContent>(response));
        Assert.Equal(("Answer.", 0), (response.Text, generated.Calls + _ran.Count));
        var notice = Assert.Single(Contents<FunctionResultContent>(response)).Result?.ToString();
        Assert.StartsWith("Error: ", notice, StringComparison.Ordinal);
        Assert.Contains("not executed", notice, StringComparison.Ordinal);
        Assert.Contains(missing ?? "schema", notice, StringComparison.Ordinal);
    }

    /// <summary>The reader is more lenient than the schema, and a value over the budget of the check in advance is not a wrong value.</summary>
    [Theory]
    [InlineData("function", """{"id":"5"}""")]
    [InlineData("apply", """{"filter":"{\"who\":\"a\",\"id\":5}"}""")]
    [InlineData("write_array", null)]
    public async Task Call_that_the_reader_of_the_arguments_accepts_asks_for_approval_and_runs(string tool, string? arguments)
    {
        var generated = new RequiredFieldsTools();
        var shapes = new Generated.ShapeTools();
        var function = tool == "write_array" ? shapes.WriteArrayTool() : ReaderTool(generated, tool);
        var call = JsonCall(function.Name, "c1", arguments ?? "{\"values\":[" + string.Join(',', Enumerable.Repeat("0", 70000)) + "]}");
        var options = new ChatOptions { Tools = [new ApprovalRequiredAIFunction(function)] };
        List<ChatMessage> history = [new(ChatRole.User, "Go.")];

        var response = await RunAsync(new ScriptedRounds(() => [call], Text).Loop(), options, streaming: false, history);

        var request = Assert.Single(Contents<ToolApprovalRequestContent>(response));
        history.AddRange(response.Messages);
        history.Add(new(ChatRole.User, [request.CreateResponse(true)]));
        await RunAsync(new ScriptedRounds(Text).Loop(), options, streaming: false, history);
        Assert.Equal(1, generated.Calls + shapes.Entries + _ran.Count);
    }

    private AIFunction ReaderTool(RequiredFieldsTools generated, string tool) => tool == "function"
        ? AIFunctionFactory.Create((int id) => { _ran.Add("delete " + id); return "done"; }, "delete")
        : generated.ZiarnoTools().Single(t => t.Name == tool);

    private sealed class OptionsRecorder(IChatClient inner, Action<ChatOptions?> record) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            record(options);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }

    [Fact]
    public async Task Own_loop_sees_no_call_from_a_stream_that_the_output_limit_cut_off()
    {
        var rounds = new ScriptedRounds(() => [new TextContent("Working. "), Call("delete", "c1")]) { Finish = ChatFinishReason.Length };
        List<AIContent> seen = [];

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var update in rounds.Loop().GetStreamingResponseAsync("Go.", new ChatOptions { Tools = [Tool("delete").AsDeclarationOnly()] }, Ct))
            {
                seen.AddRange(update.Contents);
            }
        });

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        Assert.Equal("Working. ", Assert.IsType<TextContent>(Assert.Single(seen)).Text);   // text still flows at once
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fail_mode_ends_the_turn_on_an_unresolved_placeholder_before_any_tool_runs(bool streaming)
    {
        var send = AIFunctionFactory.Create((string to) =>
        {
            _ran.Add("send");
            return to;
        }, "send");
        var rounds = new ScriptedRounds(() => [Call("read", "c1"), Call("send", "c2", ("to", "[[ZP_PERSON_1]]"))], Text);

        var error = await Assert.ThrowsAsync<ToolCallException>(() => RunAsync(rounds.Loop(ToolErrorMode.Fail), new ChatOptions { Tools = [Tool("read"), send] }, streaming));

        Assert.Equal((ToolCallFailure.InvalidArguments, "send"), (error.Reason, error.ToolName));
        Assert.Empty(_ran);
        Assert.Equal(1, rounds.Calls);
    }

    [Fact]
    public async Task Own_loop_in_Fail_mode_still_gets_a_placeholder_that_it_can_restore()
    {
        var send = AIFunctionFactory.Create((string to) => to, "send").AsDeclarationOnly();
        var rounds = new ScriptedRounds(() => [Call("send", "c1", ("to", "[[ZP_PERSON_1]]"))]);

        var response = await RunAsync(rounds.Loop(ToolErrorMode.Fail), new ChatOptions { Tools = [send] }, streaming: false);

        Assert.False(Assert.Single(Contents<FunctionCallContent>(response)).InformationalOnly);
    }

    // ---------- a cancelled turn ----------

    [Fact]
    public async Task Tool_after_the_cancellation_of_the_turn_does_not_start()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var rounds = new ScriptedRounds(() => [Call("first", "c1"), Call("second", "c2")], Text);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rounds.Loop().GetResponseAsync(
            "Go.", new ChatOptions { Tools = [Tool("first", stop.Cancel), Tool("second")] }, stop.Token));

        Assert.Equal(["first"], _ran);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public async Task Write_cancelled_during_the_policy_check_neither_starts_nor_is_audited_as_started(int? maxWrites)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var audit = new Audit();
        var tools = new Toolbox().Write(Tool("save"), trusted: true).For(new ToolContext("tenant")
        {
            WritePolicyVerifierAsync = (_, _) =>
            {
                stop.Cancel();   // a check that does not notice the cancellation
                return ValueTask.FromResult<ToolWritePolicySnapshot?>(new(ToolWriteMode.AutoExecute, "v1"));
            },
        }, audit);
        using var loop = new ToolLoopChatClient(
            new ToolRoundChatClient(new ScriptedRounds(() => [Call("save", "c1")], Text), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            new ToolLoopSettings("task", 4, null, Strict: false, MaxWriteCalls: maxWrites), null, null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.GetResponseAsync("Go.", new ChatOptions { Tools = tools }, stop.Token));

        Assert.Empty(_ran);
        Assert.DoesNotContain(audit.Records, r => r.AuditInvocationStarted != false);
    }

    [Fact]
    public async Task Cancellation_while_entering_the_AI_switch_starts_no_tool_and_closes_the_permit()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var gate = new CancellingGate(stop);
        await using var services = new ServiceCollection().AddSingleton<IAiSwitchGate>(gate).BuildServiceProvider();
        using var payer = new ZiarnoContext("company", "user").Use();
        using var actor = new Ziarno.Audit.AiAuditContext("company", "user") { Role = "buyer", Team = "purchasing" }.Use();
        using var operation = AiOperationScope.Begin("analysis");
        using var scope = new AiSwitchScope("company", "offers", "analysis", Role: "buyer", Team: "purchasing", Category: "file").Use();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ScriptedRounds(() => [Call("save", "c1")], Text).Loop(services: services)
            .GetResponseAsync("Go.", new ChatOptions { Tools = [Tool("save")] }, stop.Token));

        Assert.Empty(_ran);
        Assert.Equal((1, 1), (gate.Entered, gate.Released));
    }

    /// <summary>A call refused before the tool started has no effect to reconcile. A tool that failed may have one, so its permit stays open.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Refused_call_closes_the_permit_of_the_AI_switch_and_a_failed_one_does_not(bool allowed, int released)
    {
        var gate = new CancellingGate(null);
        await using var services = new ServiceCollection().AddSingleton<IAiSwitchGate>(gate).BuildServiceProvider();
        using var payer = new ZiarnoContext("company", "user") { Scope = "case" }.Use();
        using var actor = new Ziarno.Audit.AiAuditContext("company", "user", "case") { Role = "buyer", Team = "purchasing" }.Use();
        using var operation = AiOperationScope.Begin("analysis");
        using var scope = new AiSwitchScope("company", "offers", "analysis", Role: "buyer", Team: "purchasing", Category: "file").Use();
        var box = new Toolbox().Read(Tool("registry", () => throw new InvalidOperationException("no connection")));
        box.SealCatalog(new Dictionary<string, Uri> { ["registry"] = new("https://registry.example/") }, (_, _, _, _) => ValueTask.FromResult(allowed));
        var tools = box.For(new ToolContext("company", "user"), new Audit());

        var settings = new ToolLoopSettings("task", MaxRounds: 4, MaxCalls: null, Strict: false);
        using var loop = new ToolLoopChatClient(new Ziarno.Pipeline.NotConfiguredChatClient("unused", "unused", "callback only"), settings, null, services);
        var function = Assert.Single(tools.OfType<AIFunction>());
        var context = new FunctionInvocationContext
        {
            Function = function,
            Arguments = new AIFunctionArguments(),
            CallContent = new FunctionCallContent("c1", function.Name),
            Options = new ToolTurnState(settings, [function]).Attach(new ChatOptions { Tools = [function] }),
            Messages = [new ChatMessage(ChatRole.User, "Read the register.")],
        };

        await Assert.ThrowsAnyAsync<Exception>(() => loop.InvokeToolAsync(context, Ct).AsTask());
        Assert.Equal(allowed ? 1 : 0, _ran.Count);
        Assert.Equal((1, released), (gate.Entered, gate.Released));
    }

    [Theory]
    [InlineData("42", true)]
    [InlineData("B", false)]
    [InlineData("2147483648", false)]
    [InlineData("13.5", false)]
    public async Task Required_integer_is_checked_before_the_switch_permit(string text, bool valid)
    {
        var gate = new CancellingGate(null);
        await using var services = new ServiceCollection().AddSingleton<IAiSwitchGate>(gate).BuildServiceProvider();
        using var payer = new ZiarnoContext("company", "user") { Scope = "case" }.Use();
        using var actor = new Ziarno.Audit.AiAuditContext("company", "user", "case") { Role = "buyer", Team = "purchasing" }.Use();
        using var operation = AiOperationScope.Begin("analysis");
        using var scope = new AiSwitchScope("company", "offers", "analysis", Role: "buyer", Team: "purchasing", Category: "file").Use();
        var serializer = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        var function = AIFunctionFactory.Create((int number) => { _ran.Add("read"); return number; }, "read", serializerOptions: serializer);
        var settings = new ToolLoopSettings("task", MaxRounds: 4, MaxCalls: 1, Strict: false);
        using var loop = new ToolLoopChatClient(new Ziarno.Pipeline.NotConfiguredChatClient("unused", "unused", "callback only"), settings, null, services);
        var arguments = new AIFunctionArguments { ["number"] = JsonSerializer.SerializeToElement(text) };
        var state = new ToolTurnState(settings, [function]) { PendingRequiredFunction = function.Name };
        var context = new FunctionInvocationContext
        {
            Function = function,
            Arguments = arguments,
            CallContent = new FunctionCallContent("c1", function.Name, arguments),
            Options = state.Attach(new ChatOptions { Tools = [function] }),
            Messages = [new ChatMessage(ChatRole.User, "Read the register.")],
        };

        _ = await loop.InvokeToolAsync(context, Ct);

        var expected = valid ? 1 : 0;
        Assert.Equal((expected, expected, expected, expected), (gate.Entered, gate.Released, state.Executed, _ran.Count));
        Assert.Equal(valid ? null : function.Name, state.PendingRequiredFunction);
    }

    private sealed class CancellingGate(CancellationTokenSource? stop) : IAiSwitchGate, IAsyncDisposable
    {
        public int Entered { get; private set; }

        public int Released { get; private set; }

        public ValueTask<IAsyncDisposable?> TryEnterAsync(AiSwitchScope target, CancellationToken cancellationToken = default)
        {
            Entered++;
            stop?.Cancel();
            return ValueTask.FromResult<IAsyncDisposable?>(new Permit(this));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Permit(CancellingGate gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                gate.Released++;
                return ValueTask.CompletedTask;
            }
        }
    }

    // ---------- writes ----------

    [Fact]
    public async Task Write_over_the_limit_is_audited_as_not_started()
    {
        var audit = new Audit();
        var tools = new Toolbox().Write(Tool("save"), trusted: true).For(new ToolContext("tenant"), audit);
        using var loop = new ToolLoopChatClient(
            new ToolRoundChatClient(new ScriptedRounds(() => [Call("save", "c1"), Call("save", "c2")], Text), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            new ToolLoopSettings("task", 4, null, Strict: false, MaxWriteCalls: 1), null, null);

        await loop.GetResponseAsync("Go.", new ChatOptions { Tools = tools }, Ct);

        Assert.Equal(["save"], _ran);
        Assert.Equal([true, false], audit.Records.Select(r => r.Success));
        Assert.Equal((false, Toolbox.WriteLimitAuditError), (audit.Records[1].AuditInvocationStarted, audit.Records[1].Error));
    }

    [Fact]
    public void Generated_write_tool_cannot_be_registered_as_a_read()
    {
        var write = new WriteLimitFunctions().WriteTool();

        Assert.Throws<ArgumentException>(() => new Toolbox().Read(write));
        Assert.Throws<ArgumentException>(() => new Toolbox().Read(new Renamed(write)));
        Assert.True(new Toolbox().Write(write).TryGetToolMetadata(write.Name, out var writes, out _) && writes);
    }

    private sealed class Renamed(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public override string Name => "renamed";
    }

    private sealed class Audit : IToolAuditSink
    {
        public List<ToolAuditRecord> Records { get; } = [];

        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }
    }
}

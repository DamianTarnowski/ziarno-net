#pragma warning disable ZIARNO033
#pragma warning disable ZIARNO026
#pragma warning disable ZIARNO013
#pragma warning disable ZIARNO022
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Ziarno.Agents;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Testing;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>
/// What a durable run must never do: repeat a write with an unknown result, run a tool outside its Toolbox, lose a permission check, charge
/// somebody else or work past its deadline. Model responses are recordings served by a local server.
/// </summary>
public sealed class DurableAgentRunSafetyTests
{
    internal const string ReadCall = "anthropic-thinking-tool.json";
    internal const string WriteCall = "anthropic-strict-tool-use.json";
    internal const string FinalText = "anthropic-thinking-dropped.json";
    internal const string ReadTool = "otworz_skrzynke";
    internal const string WriteTool = "kosztorys_pozycja_zmien";

    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static AgentRunRequest Request(ToolWriteMode mode = ToolWriteMode.AutoExecute) => new()
    {
        Tenant = "firma",
        User = "jan",
        TaskName = "default",
        Prompt = "Change the item",
        IdempotencyKey = "k1",
        WriteMode = mode,
    };

    /// <summary>
    /// The write took effect and was cancelled. The next worker has a journal that does not know the call (an in-memory one after a restart),
    /// so nothing proves that the write did not happen.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task Cancelled_write_unknown_to_the_journal_does_not_run_again(bool selfJournaled, bool approved, bool plainJournal)
    {
        var store = new InMemoryAgentRunStore();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(approved ? ToolWriteMode.Suggest : ToolWriteMode.AutoExecute);

        DurableAgentRunner Worker()
        {
            IToolExecutionJournal journal = plainJournal ? new PlainJournal(new InMemoryToolExecutionJournal()) : new InMemoryToolExecutionJournal();
            AIFunction write = WriteFunction(() =>
            {
                writes++;
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            });
            return new DurableAgentRunner(Client(host), store, new Toolbox().Write(selfJournaled ? Journaled(write, journal) : write, trusted: true),
                toolJournal: selfJournaled ? null : journal);
        }

        if (approved)
        {
            var paused = await Worker().StartOrResumeAsync(request, Ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId,
                new AgentRunApprovalDecision(paused.Run.PendingApproval!.ApprovalId, Approved: true), request, stop.Token));
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().StartOrResumeAsync(request, stop.Token));
        }

        var resumed = await Worker().StartOrResumeAsync(request, Ct);

        Assert.Equal(1, writes);
        Assert.Equal((AgentRunStatus.Failed, "ToolExecutionUncertain"), (resumed.Run.Status, resumed.Run.ErrorCode));
    }

    /// <summary>The journal failed before it accepted the call: the tool did not start, so the next worker runs it instead of closing the run.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Call_that_the_journal_did_not_accept_runs_after_a_resume(bool selfJournaled, bool approved)
    {
        var store = new InMemoryAgentRunStore();
        var journal = new PlainJournal(new InMemoryToolExecutionJournal()) { FailClaims = 1 };
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(approved ? ToolWriteMode.Suggest : ToolWriteMode.AutoExecute);
        DurableAgentRunner Worker()
        {
            var write = WriteFunction(() => writes++);
            return new(Client(host), store, new Toolbox().Write(selfJournaled ? Journaled(write, journal) : write, trusted: true), toolJournal: selfJournaled ? null : journal);
        }

        if (approved)
        {
            var paused = await Worker().StartOrResumeAsync(request, Ct);
            await Assert.ThrowsAsync<IOException>(() => Worker().ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId,
                new AgentRunApprovalDecision(paused.Run.PendingApproval!.ApprovalId, Approved: true), request, Ct));
            Assert.Null((await store.GetAsync("firma", paused.Run.RunId, Ct))!.ActiveToolCall);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => Worker().StartOrResumeAsync(request, Ct));
        }

        Assert.Equal(0, writes);

        var resumed = await Worker().StartOrResumeAsync(request, Ct);

        Assert.Equal(AgentRunStatus.Completed, resumed.Run.Status);
        Assert.Equal(1, writes);
    }

    /// <summary>The application stopped while the tool's own journal was accepting the call: the tool did not start.</summary>
    [Fact]
    public async Task Tool_with_its_own_journal_runs_after_a_stop_during_the_claim()
    {
        var store = new InMemoryAgentRunStore();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var journal = new PlainJournal(new InMemoryToolExecutionJournal()) { FailClaims = 1, OnFailedClaim = stop.Cancel };
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(ToolWriteMode.AutoExecute);
        DurableAgentRunner Worker() => new(Client(host), store, new Toolbox().Write(Journaled(WriteFunction(() => writes++), journal), trusted: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().StartOrResumeAsync(request, stop.Token));
        Assert.Equal(0, writes);

        var resumed = await Worker().StartOrResumeAsync(request, Ct);

        Assert.Equal(AgentRunStatus.Completed, resumed.Run.Status);
        Assert.Equal(1, writes);
    }

    /// <summary>The store or the journal answered after the application had stopped: the tool did not start, and nothing is left behind.</summary>
    [Theory]
    [InlineData(null, "mark")]
    [InlineData(false, "mark")]
    [InlineData(true, "mark")]
    [InlineData(false, "claim")]
    [InlineData(true, "claim")]
    public async Task Tool_runs_after_a_stop_that_came_before_its_start(bool? selfJournaled, string during)
    {
        var store = new InMemoryAgentRunStore();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var journal = new PlainJournal(new InMemoryToolExecutionJournal()) { OnClaimed = during == "claim" ? stop.Cancel : null };
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(ToolWriteMode.AutoExecute);
        DurableAgentRunner Worker()
        {
            var write = WriteFunction(() => writes++);
            return new(Client(host), during == "mark" ? new StopAfterMarkStore(store, stop) : store,
                new Toolbox().Write(selfJournaled == true ? Journaled(write, journal) : write, trusted: true), toolJournal: selfJournaled == false ? journal : null);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().StartOrResumeAsync(request, stop.Token));
        Assert.Equal(0, writes);

        var resumed = await Worker().StartOrResumeAsync(request, Ct);

        Assert.Equal((AgentRunStatus.Completed, 1), (resumed.Run.Status, writes));
    }

    /// <summary>The application stopped during the check of the write policy that comes right before a write. The journal of the runner frees its entry.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Write_runs_after_a_stop_during_the_check_of_the_write_policy(bool runnerJournal)
    {
        var journal = runnerJournal ? new InMemoryToolExecutionJournal() : null;
        var store = new InMemoryAgentRunStore();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(ToolWriteMode.AutoExecute);
        request = request with
        {
            WritePolicyVerifierAsync = (_, ct) =>
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult<ToolWritePolicySnapshot?>(new(ToolWriteMode.AutoExecute, "v1"));
            },
        };
        DurableAgentRunner Worker() => new(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true), toolJournal: journal);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().StartOrResumeAsync(request, stop.Token));
        Assert.Equal(0, writes);

        var resumed = await Worker().StartOrResumeAsync(
            request with { WritePolicyVerifierAsync = static (_, _) => ValueTask.FromResult<ToolWritePolicySnapshot?>(new(ToolWriteMode.AutoExecute, "v1")) }, Ct);

        Assert.Equal((AgentRunStatus.Completed, 1), (resumed.Run.Status, writes));
    }

    /// <summary>A journal that does not answer must not keep the run: its lease would be renewed, and no other worker could go on with it.</summary>
    [Fact]
    public async Task Journal_that_does_not_answer_does_not_hold_a_stopped_run()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        var request = Request(ToolWriteMode.AutoExecute) with
        {
            WritePolicyVerifierAsync = (_, ct) =>
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult<ToolWritePolicySnapshot?>(null);
            },
        };
        var journal = new PlainJournal(new InMemoryToolExecutionJournal()) { HangOnRelease = true };
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), new Toolbox().Write(WriteFunction(() => { }), trusted: true), toolJournal: journal);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.StartOrResumeAsync(request, stop.Token)).WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    /// <summary>The write has run and its result is in the checkpoint, so the run goes on without the journal.</summary>
    [Fact]
    public async Task Journal_that_does_not_answer_does_not_hold_a_run_after_a_write()
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var journal = new PlainJournal(new InMemoryToolExecutionJournal()) { HangOnComplete = true };
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), new Toolbox().Write(WriteFunction(() => writes++), trusted: true), toolJournal: journal);

        var result = await runner.StartOrResumeAsync(Request(ToolWriteMode.AutoExecute), Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Equal((AgentRunStatus.Completed, 1), (result.Run.Status, writes));
    }

    private sealed class StopAfterMarkStore(IAgentRunStore inner, CancellationTokenSource stop) : DelegatingAgentRunStore(inner)
    {
        public override async Task<AgentRunRecord?> MarkToolCallStartedAsync(string tenant, string runId, int expectedVersion, Guid leaseFence,
            AgentRunActiveToolCall call, DateTimeOffset? leaseUntilUtc = null, CancellationToken cancellationToken = default)
        {
            var marked = await base.MarkToolCallStartedAsync(tenant, runId, expectedVersion, leaseFence, call, leaseUntilUtc, cancellationToken);
            stop.Cancel();
            return marked;
        }
    }

    /// <summary>A running tool called another one, whose journal did not accept the call. The first one has already written, so it does not run again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unaccepted_call_inside_a_running_tool_does_not_repeat_that_tool(bool outerJournaled)
    {
        var store = new InMemoryAgentRunStore();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var broken = new PlainJournal(new InMemoryToolExecutionJournal()) { FailClaims = 1, OnFailedClaim = stop.Cancel };
        var inner = new Toolbox().Write(Journaled(WriteFunction(() => { }), broken), trusted: true).For(new ToolContext("firma", "jan", ToolWriteMode.AutoExecute)
        {
            Items = new Dictionary<string, object?> { [DurableAgentRunner.ExecutionIdContextKey] = "inner" },
        }).OfType<AIFunction>().Single();
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(ToolWriteMode.AutoExecute);
        var journal = new InMemoryToolExecutionJournal();
        DurableAgentRunner Worker()
        {
            var write = WriteFunction(() =>
            {
                writes++;
                inner.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["pozycja"] = "a", ["ilosc"] = "1", ["uzasadnienie"] = "b" }), stop.Token).AsTask().GetAwaiter().GetResult();
            });
            return new(Client(host), store, new Toolbox().Write(outerJournaled ? Journaled(write, journal) : write, trusted: true));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker().StartOrResumeAsync(request, stop.Token));
        var resumed = await Worker().StartOrResumeAsync(request, Ct);

        Assert.Equal(1, writes);
        Assert.Equal((AgentRunStatus.Failed, "ToolExecutionUncertain"), (resumed.Run.Status, resumed.Run.ErrorCode));
    }

    private static AIFunction Journaled(AIFunction write, IToolExecutionJournal journal) => write.WithJournal(journal, new ToolJournalOptions
    {
        Version = "v1",
        ExecutionId = static (context, _) => (string)context.Items![DurableAgentRunner.ExecutionIdContextKey]!,
        ResultRetention = TimeSpan.FromHours(1),
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_demand_tool_session_in_ChatOptions_is_refused(bool withToolbox)
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var options = new OnDemandToolCatalog([new ToolGroup("costs", "Cost estimate", [WriteTool]), new ToolGroup("mail", "Mailbox", [ReadTool])])
            .CreateSession([WriteFunction(() => writes++), AIFunctionFactory.Create((string litera) => litera, ReadTool)], ["costs"]).Apply();
        options.Tools = null;   // the session alone gives the functions to the chat loop
        var request = Request(ToolWriteMode.ReadOnly) with { ChatOptions = options };
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), withToolbox ? new Toolbox() : null);

        await Assert.ThrowsAsync<ArgumentException>(() => runner.StartOrResumeAsync(request, Ct));

        Assert.Equal(0, writes);
        Assert.Equal(0, provider.Connections);
    }

    [Fact]
    public async Task Run_created_with_a_write_policy_verifier_does_not_resume_without_it()
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true));
        var denied = Request(ToolWriteMode.Suggest) with { WritePolicyVerifierAsync = (_, _) => ValueTask.FromResult<ToolWritePolicySnapshot?>(null) };
        var withoutVerifier = denied with { WritePolicyVerifierAsync = null };

        var paused = await runner.StartOrResumeAsync(denied, Ct);
        var decision = new AgentRunApprovalDecision(paused.Run.PendingApproval!.ApprovalId, Approved: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId, decision, withoutVerifier, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartOrResumeAsync(withoutVerifier, Ct));

        // The refusal did not use up the decision, and with the verifier the write is still denied.
        var done = await runner.ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId, decision, denied, Ct);
        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
        Assert.Equal(0, writes);
    }

    /// <summary>In AutoExecute nobody is asked, so without the verifier the write would run with no check at all.</summary>
    [Fact]
    public async Task Automatic_write_does_not_run_when_the_resume_omits_the_verifier()
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), store, new Toolbox().Write(WriteFunction(() => writes++), trusted: true));
        var denied = Request() with { WritePolicyVerifierAsync = (_, _) => ValueTask.FromResult<ToolWritePolicySnapshot?>(null) };
        var withoutVerifier = denied with { WritePolicyVerifierAsync = null };
        await Assert.ThrowsAsync<LlmException>(() => runner.StartOrResumeAsync(denied, Ct));
        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartOrResumeAsync(withoutVerifier, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ResumeAsync("firma", run.RunId, withoutVerifier, Ct));
        Assert.Equal(1, provider.Connections);

        await runner.StartOrResumeAsync(denied, Ct);
        Assert.Equal(0, writes);
    }

    /// <summary>A record saved before the verifier requirement was stored: the setting reads as false and the run goes on.</summary>
    [Fact]
    public void Configuration_saved_without_the_verifier_requirement_still_loads()
    {
        var saved = System.Text.Json.JsonSerializer.Deserialize(
            """{"writeMode":"Suggest","limits":{"maxSteps":16,"requireKnownCostWhenBudgeted":true,"maxDuration":"1.00:00:00","approvalTimeout":"1.00:00:00","leaseDuration":"00:02:00","maxToolResultChars":64000},"failOnToolException":false}""",
            AgentRunJson.Default.AgentRunPersistedConfiguration)!;

        Assert.False(saved.RequiresWritePolicyVerifier);
        Assert.True(saved.Limits.MatchesPersisted(new AgentRunLimits()));

        var written = System.Text.Json.JsonSerializer.Serialize(saved with { RequiresWritePolicyVerifier = true }, AgentRunJson.Default.AgentRunPersistedConfiguration);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize(written, AgentRunJson.Default.AgentRunPersistedConfiguration)!.RequiresWritePolicyVerifier);
    }

    /// <summary>A policy version observed in an earlier step proves the verifier also in a record that does not say so.</summary>
    [Fact]
    public async Task Observed_policy_version_requires_the_verifier_in_an_older_record()
    {
        var store = new InMemoryAgentRunStore();
        var request = Request();
        await store.CreateOrGetAsync(new AgentRunCreateRequest("r1", "firma", "jan", null, null, request.ComputeFingerprint(), "default",
            TimeProvider.System.GetUtcNow().AddHours(1), false, [new AgentRunMessageSnapshot("user", request.Prompt)])
        { WriteMode = request.WriteMode, Limits = request.Limits }, Ct);
        var lease = await store.TryAcquireLeaseAsync("firma", "r1", "old-worker", TimeSpan.FromMinutes(2), Ct);
        await store.AppendCheckpointAsync("firma", "r1", new AgentRunCheckpoint
        {
            ExpectedVersion = lease!.Version,
            LeaseFence = lease.Fence,
            NewStatus = AgentRunStatus.Running,
            Step = new AgentRunStepRecord(0, AgentRunStepKind.ToolCall, TimeProvider.System.GetUtcNow()),
            GuardState = new AgentRunGuardState(ObservedPolicyVersion: "v1"),
        }, Ct);
        await store.ReleaseLeaseAsync("firma", "r1", lease.Fence, Ct);
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), store, new Toolbox());

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ResumeAsync("firma", "r1", request, Ct));

        var done = await runner.ResumeAsync("firma", "r1", request with
        {
            WritePolicyVerifierAsync = (_, _) => ValueTask.FromResult<ToolWritePolicySnapshot?>(new ToolWritePolicySnapshot(ToolWriteMode.AutoExecute, "v1")),
        }, Ct);
        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
    }

    [Theory]
    [InlineData("other", "jan", "case-1")]
    [InlineData("firma", "eva", "case-1")]
    [InlineData("firma", null, "case-1")]
    [InlineData("firma", "jan", "case-2")]
    [InlineData("firma", "jan", null)]
    public async Task Another_payer_in_ChatOptions_is_refused(string tenant, string? user, string? scope)
    {
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore());
        var own = new ChatOptions().WithBudget(new BudgetSubject("firma", "jan") { Scope = "case-1" });
        var request = Request() with { Scope = "case-1", ChatOptions = own };

        await Assert.ThrowsAsync<ArgumentException>(() => runner.StartOrResumeAsync(
            request with { ChatOptions = new ChatOptions().WithBudget(new BudgetSubject(tenant, user) { Scope = scope }) }, Ct));
        Assert.Equal(0, provider.Connections);

        Assert.Equal(AgentRunStatus.Completed, (await runner.StartOrResumeAsync(request, Ct)).Run.Status);
        Assert.NotNull(own.AdditionalProperties);   // the caller's options are not changed
        Assert.NotEmpty(own.AdditionalProperties);
    }

    /// <summary>
    /// The recorded response with the stop reason changed to the output limit. A client that reports the limit only as the finish reason and a
    /// provider that throws give the same result: the write does not run and the run keeps the usage of the paid response.
    /// </summary>
    [Theory]
    [InlineData(false, ToolWriteMode.AutoExecute)]
    [InlineData(false, ToolWriteMode.Suggest)]
    [InlineData(true, ToolWriteMode.AutoExecute)]
    [InlineData(true, ToolWriteMode.Suggest)]
    public async Task Tool_call_cut_off_by_the_output_limit_neither_runs_nor_waits_for_approval(bool customClient, ToolWriteMode mode)
    {
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        await using var provider = new FaultyProvider(
            customClient ? Recorded(WriteCall) : Changed(WriteCall, root => root["stop_reason"] = "max_tokens"), Recorded(FinalText));
        using var host = Host(provider);
        var runner = customClient
            ? new DurableAgentRunner(new CutOffClient(Client(host).Chat("default")), new InMemoryAgentRunStore(), toolbox)
            : new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), toolbox);

        var result = await runner.StartOrResumeAsync(Request(mode), Ct);

        Assert.Equal((AgentRunStatus.Failed, nameof(LlmErrorKind.OutputTruncated)), (result.Run.Status, result.Run.ErrorCode));
        Assert.Null(result.Run.PendingApproval);
        Assert.Empty(result.Run.PendingToolCalls);
        Assert.Equal(0, writes);
        Assert.Equal(1, provider.Connections);
        Assert.Equal((4 + 11119, 122), (result.Run.TotalInputTokens, result.Run.TotalOutputTokens));
        Assert.True(result.Run.TotalCost > 0m);
        Assert.Equal("USD", result.Run.Currency);
    }

    /// <summary>Some servers give every call of one response the same identifier. Each of them is a separate instruction with its own execution id.</summary>
    [Theory]
    [InlineData(ToolWriteMode.AutoExecute)]
    [InlineData(ToolWriteMode.Suggest)]
    public async Task Calls_of_one_response_with_the_same_identifier_all_run(ToolWriteMode mode)
    {
        List<string> executions = [];
        var write = WriteFunction(() => executions.Add((string)FunctionContext!.Items![DurableAgentRunner.ExecutionIdContextKey]!));
        var toolbox = new Toolbox().Write(new CapturingFunction(write), trusted: true);
        await using var provider = new FaultyProvider(
            Changed(WriteCall, static root => root["content"]!.AsArray().Add(root["content"]![0]!.DeepClone())), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(), toolbox, toolJournal: new InMemoryToolExecutionJournal());

        var result = await runner.StartOrResumeAsync(Request(mode), Ct);
        for (var i = 0; i < 3 && result.Run.PendingApproval is { } approval; i++)
        {
            result = await runner.ResolveApprovalAndResumeAsync("firma", "jan", result.Run.RunId,
                new AgentRunApprovalDecision(approval.ApprovalId, Approved: true), Request(mode), Ct);
        }

        Assert.Equal(AgentRunStatus.Completed, result.Run.Status);
        Assert.Equal(3, executions.Distinct().Count());
        Assert.Equal(3, executions.Count);
        // The first call keeps the identifier that journals of runs in progress already hold.
        var callId = result.Run.Messages.First(m => m.ToolCalls is not null).ToolCalls![0].CallId;
        Assert.Equal(DurableAgentRunner.ComputeToolExecutionId(result.Run.RunId, callId), executions[0]);
    }

    /// <summary>The client ignores cancellation and answers after the deadline: the usage stays, the answer does not complete the run.</summary>
    [Fact]
    public async Task Answer_after_the_deadline_does_not_complete_the_run()
    {
        var clock = Clock();
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var client = new SlowClient(Client(host).Chat("default"), () => clock.Advance(TimeSpan.FromSeconds(20)));
        var runner = new DurableAgentRunner(client, new InMemoryAgentRunStore(clock), time: clock);

        var result = await runner.StartOrResumeAsync(Limited(), Ct);

        AssertDeadline(result.Run, "max_duration");
        Assert.Null(result.Run.FinalText);
        Assert.True(result.Run.TotalInputTokens > 0);
        Assert.True(result.Run.TotalCost > 0m);
    }

    [Fact]
    public async Task Deadline_interrupts_a_model_call_and_keeps_its_cost()
    {
        var clock = Clock();
        await using var provider = new FaultyProvider(FaultyReply.Silent());
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(clock), time: clock);

        var running = runner.StartOrResumeAsync(Limited(), Ct);
        await provider.WaitForRequestsAsync(1, TimeSpan.FromSeconds(10), Ct);
        clock.Advance(TimeSpan.FromSeconds(20));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        AssertDeadline(result.Run, "max_duration");
        Assert.True(result.Run.TotalInputTokens > 0);   // the estimate of the interrupted call, the same as in the budget
        Assert.True(result.Run.TotalCost > 0m);
    }

    /// <summary>An interrupted read just ends the run; an interrupted write has an unknown result, in the run and in the journal.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Deadline_or_activity_cutoff_interrupts_a_tool_in_progress(bool write, bool cutoff)
    {
        var clock = Clock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Work(CancellationToken ct)
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        }

        var toolbox = write
            ? new Toolbox().Write(AIFunctionFactory.Create((string pozycja, string ilosc, string uzasadnienie, CancellationToken ct) => Work(ct), WriteTool), trusted: true)
            : new Toolbox().Read(AIFunctionFactory.Create((string litera, CancellationToken ct) => Work(ct), ReadTool), trusted: true);
        var journal = new InMemoryToolExecutionJournal(clock);
        await using var provider = new FaultyProvider(Recorded(write ? WriteCall : ReadCall));
        using var host = Host(provider);
        var activities = new Activities();
        var runner = new DurableAgentRunner(Client(host), new InMemoryAgentRunStore(clock), toolbox, activityCoordinator: activities, time: clock, toolJournal: journal);

        var running = runner.StartOrResumeAsync(Limited() with { ActivityOwner = new AiActivityOwner("app", "jan") }, Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        if (cutoff)
        {
            activities.Last!.Cancel();
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(20));
        }

        var result = await running.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        if (cutoff)
        {
            Assert.Equal((AgentRunStatus.Cancelled, AgentRunLimitReason.ActivityRefused, write ? "ToolExecutionUncertain" : "activity_cancelled"),
                (result.Run.Status, result.Run.LimitReason, result.Run.ErrorCode));
        }
        else
        {
            AssertDeadline(result.Run, write ? "ToolExecutionUncertain" : "max_duration");
        }

        var callId = result.Run.Messages.Single(m => m.ToolCalls is not null).ToolCalls![0].CallId;
        var entry = await journal.GetAsync("firma", DurableAgentRunner.ComputeToolExecutionId(result.Run.RunId, callId), Ct);
        Assert.Equal(ToolExecutionState.Uncertain, entry!.State);
    }

    /// <summary>The worker crashed after the write and before its checkpoint, and nobody resumed the run before the deadline.</summary>
    [Fact]
    public async Task Interrupted_write_stays_visible_when_the_run_is_closed_after_its_deadline()
    {
        var clock = Clock();
        var store = new InMemoryAgentRunStore(clock);
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall));
        using var host = Host(provider);
        await Assert.ThrowsAsync<IOException>(() => new DurableAgentRunner(
            Client(host), new DurableAgentRunRecoveryTests.CrashOnceOnToolCheckpointStore(store), toolbox, time: clock).StartOrResumeAsync(Limited(), Ct));

        clock.Advance(TimeSpan.FromSeconds(20));
        var result = await new DurableAgentRunner(Client(host), store, toolbox, time: clock).StartOrResumeAsync(Limited(), Ct);

        AssertDeadline(result.Run, "ToolExecutionUncertain");
        Assert.Equal(1, writes);
    }

    internal static AgentRunRequest Limited() => Request() with { Limits = new AgentRunLimits { MaxDuration = TimeSpan.FromSeconds(10) } };

    internal static void AssertDeadline(AgentRunRecord run, string code) => Assert.Equal(
        (AgentRunStatus.LimitExceeded, AgentRunLimitReason.MaxDuration, code, null), (run.Status, run.LimitReason, run.ErrorCode, run.ActiveToolCall));

    internal static DurableAgentRunLeaseTests.TimerDrivenClock Clock() => new(new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero));

    internal static AIFunction WriteFunction(Action onCall) => AIFunctionFactory.Create((string pozycja, string ilosc, string uzasadnienie) =>
    {
        onCall();
        return $"done:{pozycja}:{ilosc}";
    }, WriteTool);

    internal static IZiarno Client(ServiceProvider host) => host.GetRequiredService<IZiarno>();

    internal static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    internal static FaultyReply Recorded(string name) => FaultyReply.Body(Fixture(name));

    internal static FaultyReply Changed(string name, Action<JsonNode> change)
    {
        var root = JsonNode.Parse(Fixture(name))!;
        change(root);
        return FaultyReply.Body(root.ToJsonString());
    }

    internal static ServiceProvider Host(FaultyProvider provider, int breakAfterFailures = 3, ILlmUsageSink? sink = null)
    {
        var services = new ServiceCollection();
        if (sink is not null)
        {
            services.AddSingleton(sink);
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Failover.BreakAfterFailures = breakAfterFailures;
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = provider.Url, ApiKey = "test-key" };
            o.Models["m"] = new()
            {
                Provider = "p",
                Model = "claude-haiku-5-5",
                Pricing = new() { Currency = "USD", InputPerMillion = 1.00m, OutputPerMillion = 5.00m, CachedInputPerMillion = 0.10m, CacheWriteInputPerMillion = 1.25m },
            };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    private static readonly AsyncLocal<ToolContext?> Captured = new();

    private static ToolContext? FunctionContext => Captured.Value;

    /// <summary>Exposes the tool context of the call to the function.</summary>
    private sealed class CapturingFunction(AIFunction inner) : DelegatingAIFunction(inner)
    {
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Captured.Value = ToolContext.From(arguments);
            return base.InvokeCoreAsync(arguments, cancellationToken);
        }
    }

    private sealed class TestActivity(AiActivityOwner owner) : AiActivity(owner)
    {
        public void Cancel() => RequestCancellation();

        protected override ValueTask OnCompletedAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Admits every activity and gives the test the last one.</summary>
    private sealed class Activities : IAiActivityCoordinator
    {
        public TestActivity? Last { get; private set; }

        public ValueTask<AiActivityAdmission> TryBeginAsync(AiActivityOwner owner, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AiActivityAdmission>(new AiActivityAdmission.Accepted(Last = new TestActivity(owner)));

        public ValueTask BlockAsync(AiActivityOwner owner, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AiActivityDrainResult> DrainAsync(AiActivityOwner owner, TimeSpan timeout, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AiActivityDecision> ForgetBlockedOwnerAsync(AiActivityOwner owner, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A client that reports the output limit only as the finish reason.</summary>
    private sealed class CutOffClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            response.FinishReason = ChatFinishReason.Length;
            return response;
        }
    }

    /// <summary>A client that ignores cancellation and answers after <paramref name="wait"/>.</summary>
    internal sealed class SlowClient(IChatClient inner, Action wait) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, CancellationToken.None);
            wait();
            return response;
        }
    }

    /// <summary>A journal without the <see cref="IExistingToolExecutionJournal"/> capability.</summary>
    private sealed class PlainJournal(IToolExecutionJournal inner) : IToolExecutionJournal
    {
        /// <summary>How many claims fail as if the connection to the database broke.</summary>
        public int FailClaims { get; set; }

        /// <summary>What happens at a failed claim, for example the application stops.</summary>
        public Action? OnFailedClaim { get; init; }

        /// <summary>The database does not answer when an entry is withdrawn.</summary>
        public bool HangOnRelease { get; init; }

        /// <summary>The database does not answer when a result is saved.</summary>
        public bool HangOnComplete { get; init; }

        /// <summary>What happens when a claim has been stored and the answer has not come back yet.</summary>
        public Action? OnClaimed { get; init; }

        public async Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            if (FailClaims-- <= 0)
            {
                var claim = await inner.ClaimAsync(request, lease, ct);
                OnClaimed?.Invoke();
                return claim;
            }

            OnFailedClaim?.Invoke();
            ct.ThrowIfCancellationRequested();
            throw new IOException("The connection to the database broke.");
        }

        public async Task<bool> ReleaseAsync(string tenant, string id, Guid fence, CancellationToken ct = default)
        {
            if (HangOnRelease) await Task.Delay(Timeout.Infinite, ct);
            return await inner.ReleaseAsync(tenant, id, fence, ct);
        }

        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string id, string? actor, TimeSpan lease, CancellationToken ct = default) => inner.ClaimUndoAsync(tenant, id, actor, lease, ct);
        public async Task CompleteAsync(string tenant, string id, Guid fence, ToolStoredResult result, CancellationToken ct = default)
        {
            if (HangOnComplete) await Task.Delay(Timeout.Infinite, ct);
            await inner.CompleteAsync(tenant, id, fence, result, ct);
        }

        public Task MarkUncertainAsync(string tenant, string id, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default) => inner.MarkUncertainAsync(tenant, id, fence, failure, ct);
        public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string id, CancellationToken ct = default) => inner.GetAsync(tenant, id, ct);
        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string id, CancellationToken ct = default) => inner.GetEventsAsync(tenant, id, ct);
        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => inner.PurgeResultsAsync(tenant, olderThan, ct);
    }
}

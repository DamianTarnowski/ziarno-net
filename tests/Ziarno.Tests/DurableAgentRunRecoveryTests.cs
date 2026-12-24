#pragma warning disable ZIARNO033
#pragma warning disable ZIARNO026
#pragma warning disable ZIARNO013
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Agents;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Testing;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>
/// Recovery of a durable run: provider errors, a crash after a tool ran and before its checkpoint, and write approvals. Model responses are
/// recordings served by a local server; the tool names and arguments come from them.
/// </summary>
public sealed class DurableAgentRunRecoveryTests
{
    /// <summary>Asks for the tool <see cref="ReadTool"/>.</summary>
    private const string ReadCall = "anthropic-thinking-tool.json";

    /// <summary>Asks for the tool <see cref="WriteTool"/>, always with the same call identifier.</summary>
    private const string WriteCall = "anthropic-strict-tool-use.json";

    private const string FinalText = "anthropic-thinking-dropped.json";
    private const string ReadTool = "otworz_skrzynke";
    private const string WriteTool = "kosztorys_pozycja_zmien";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentRunRequest Request(ToolWriteMode mode = ToolWriteMode.AutoExecute) => new()
    {
        Tenant = "firma",
        User = "jan",
        TaskName = "default",
        Prompt = "Change the item",
        IdempotencyKey = "k1",
        WriteMode = mode,
    };

    /// <summary>A temporary provider outage leaves the run ready to be resumed: the completed steps stay and the same idempotency key continues.</summary>
    [Fact]
    public async Task Transient_provider_error_leaves_the_run_ready_to_resume()
    {
        var store = new InMemoryAgentRunStore();
        var reads = 0;
        var toolbox = ReadToolbox(() => reads++, "box");

        await using var failing = new FaultyProvider(Recorded(ReadCall), FaultyReply.ServerError(503));
        using var failingHost = Host(failing);
        var error = await Assert.ThrowsAsync<LlmException>(() => Runner(failingHost, store, toolbox).StartOrResumeAsync(Request(), Ct));
        Assert.True(error.IsTransient);

        var waiting = Assert.Single(await store.ListRunsAsync("firma", AgentRunStatus.Running, cancellationToken: Ct));
        Assert.Equal(waiting.RunId, error.Data[DurableAgentRunner.RunIdContextKey]);
        Assert.Null(waiting.LeaseUntilUtc);
        Assert.Null(waiting.ErrorCode);
        Assert.Equal(2, waiting.StepsCompleted);
        Assert.Equal(AgentRunStepKind.Failed, waiting.Steps[^1].Kind);
        Assert.Contains(error.Kind.ToString(), waiting.Steps[^1].Summary, StringComparison.Ordinal);

        await using var working = new FaultyProvider(Recorded(FinalText));
        using var workingHost = Host(working);
        var done = await Runner(workingHost, store, toolbox).StartOrResumeAsync(Request(), Ct);

        Assert.Equal((AgentRunStatus.Completed, waiting.RunId), (done.Run.Status, done.Run.RunId));
        Assert.Null(done.Run.ErrorCode);
        Assert.Equal(1, reads);
    }

    /// <summary>Resuming in a loop does not last until the run deadline: the twentieth consecutive failed turn ends the run like a permanent error.</summary>
    [Fact]
    public async Task Consecutive_transient_errors_have_a_limit_and_a_successful_turn_starts_the_count_again()
    {
        var store = new InMemoryAgentRunStore();
        var outage = FaultyReply.ServerError(503);
        await using var provider = new FaultyProvider(
            [.. Enumerable.Repeat(outage, 19), Recorded(ReadCall), .. Enumerable.Repeat(outage, 20)]);
        using var host = Host(provider);
        var runner = Runner(host, store, ReadToolbox(() => { }, "box"));

        // 19 failures, then a resume with a successful turn and the first failure of a new series, then 18 more: still ready to resume.
        LlmException? last = null;
        for (var i = 0; i < 19 + 1 + 18; i++)
        {
            last = await Assert.ThrowsAsync<LlmException>(() => runner.StartOrResumeAsync(Request(), Ct));
        }

        var failed = await runner.StartOrResumeAsync(Request(), Ct);
        Assert.Equal((AgentRunStatus.Failed, last!.Kind.ToString()), (failed.Run.Status, failed.Run.ErrorCode));
        Assert.Equal(2, failed.Run.StepsCompleted);
        Assert.Equal(40, provider.Requests.Count);
        Assert.False((await runner.StartOrResumeAsync(Request(), Ct)).ExecutedAnyStep);
        Assert.Equal(40, provider.Requests.Count);
    }

    /// <summary>A daily limit passes by itself, so the run waits. A lack of credit has no end date, so it ends the run.</summary>
    [Fact]
    public async Task Exhausted_quota_with_a_known_reset_leaves_the_run_ready_to_resume()
    {
        var store = new InMemoryAgentRunStore();
        await using var limited = new FaultyProvider(FaultyReply.RateLimited(body: Fixture("google-errors/gemini-api-429-per-day.json")));
        using var limitedHost = Host(limited, gemini: true);

        var error = await Assert.ThrowsAsync<LlmException>(() => Runner(limitedHost, store).StartOrResumeAsync(Request(), Ct));

        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        var reset = Assert.NotNull(error.QuotaResetAt);
        var waiting = Assert.Single(await store.ListRunsAsync("firma", AgentRunStatus.Running, cancellationToken: Ct));
        Assert.Equal(waiting.RunId, error.Data[DurableAgentRunner.RunIdContextKey]);
        Assert.Contains(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"after {reset.UtcDateTime:yyyy-MM-dd HH:mm} UTC"),
            waiting.Steps[^1].Summary, StringComparison.Ordinal);

        await using var renewed = new FaultyProvider(Recorded("gemini-api/text.json"));
        using var renewedHost = Host(renewed, gemini: true);
        var done = await Runner(renewedHost, store).StartOrResumeAsync(Request(), Ct);
        Assert.Equal((AgentRunStatus.Completed, waiting.RunId), (done.Run.Status, done.Run.RunId));

        await using var unpaid = new FaultyProvider(FaultyReply.BadRequest(
            """{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API."}}"""));
        using var unpaidHost = Host(unpaid);
        var noCredit = await Runner(unpaidHost, store).StartOrResumeAsync(Request() with { IdempotencyKey = "k2" }, Ct);
        Assert.Equal((AgentRunStatus.Failed, nameof(LlmErrorKind.QuotaExhausted)), (noCredit.Run.Status, noCredit.Run.ErrorCode));
    }

    [Fact]
    public async Task Permanent_provider_error_ends_the_run_at_once()
    {
        await using var provider = new FaultyProvider(FaultyReply.BadRequest());
        using var host = Host(provider);

        var result = await Runner(host, new InMemoryAgentRunStore()).StartOrResumeAsync(Request(), Ct);

        Assert.Equal((AgentRunStatus.Failed, nameof(LlmErrorKind.InvalidRequest)), (result.Run.Status, result.Run.ErrorCode));
    }

    /// <summary>
    /// A server compatible with OpenAI may number the calls from the beginning in every response: the same identifier in a later turn is a new
    /// instruction, not a replay from the journal.
    /// </summary>
    [Theory]
    [InlineData(ToolWriteMode.AutoExecute)]
    [InlineData(ToolWriteMode.Suggest)]
    public async Task The_same_call_identifier_in_a_later_turn_runs_the_write_again(ToolWriteMode mode)
    {
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = Runner(host, new InMemoryAgentRunStore(), toolbox, new InMemoryToolExecutionJournal());

        var result = await runner.StartOrResumeAsync(Request(mode), Ct);
        for (var i = 0; i < 2 && result.Run.PendingApproval is { } approval; i++)
        {
            result = await runner.ResolveApprovalAndResumeAsync("firma", "jan", result.Run.RunId,
                new AgentRunApprovalDecision(approval.ApprovalId, Approved: true), Request(mode), Ct);
        }

        Assert.Equal(AgentRunStatus.Completed, result.Run.Status);
        Assert.Equal(2, writes);
    }

    /// <summary>
    /// A library update in the middle of a write: the old version marked the start with an identifier computed without the occurrence number,
    /// did the write and crashed before the checkpoint. The new version must use the saved identifier and replay the result, also when it
    /// would refuse the arguments of a new call.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Write_done_by_an_older_version_is_not_repeated_after_an_update(bool selfJournaled, bool refusedNow)
    {
        var time = TimeProvider.System;
        var store = new InMemoryAgentRunStore();
        var journal = new InMemoryToolExecutionJournal();
        var writes = 0;
        AIFunction write = AIFunctionFactory.Create((string id, int amount, string note = "") =>
        {
            writes++;
            return $"write:{id}:{amount}";
        }, "book_invoice");
        if (selfJournaled)
        {
            write = write.WithJournal(journal, new ToolJournalOptions
            {
                Version = "v1",
                ExecutionId = static (context, _) => (string)context.Items![DurableAgentRunner.ExecutionIdContextKey]!,
                ResultRetention = TimeSpan.FromHours(1),
            });
        }

        var toolbox = new Toolbox().Write(write, trusted: true);
        var request = Request() with { IdempotencyKey = null };
        const string RunId = "run-from-before-the-update";
        var args = refusedNow ? """{"amount":10,"id":"FV-1","memo":"x"}""" : """{"amount":10,"id":"FV-1"}""";
        var call = new AgentRunToolCallSnapshot("call_0", "book_invoice", args);

        // The first "call_0" had unreadable arguments and ran nothing; the old version ran the second "call_0".
        await store.CreateOrGetAsync(new AgentRunCreateRequest(RunId, request.Tenant, request.User, null, null, request.ComputeFingerprint(), request.TaskName,
            time.GetUtcNow().AddHours(1), false,
            [
                new AgentRunMessageSnapshot("user", request.Prompt),
                new AgentRunMessageSnapshot("assistant", ToolCalls: [call with { ArgumentsJson = "{}", InvalidArguments = true }]),
                new AgentRunMessageSnapshot("tool", ToolResults: [new AgentRunToolResultSnapshot("call_0", "unreadable arguments", IsError: true)]),
            ]) { WriteMode = request.WriteMode, Limits = request.Limits }, Ct);
        var lease = await store.TryAcquireLeaseAsync(request.Tenant, RunId, "old-worker", TimeSpan.FromMinutes(2), Ct);
        var turn = await store.AppendCheckpointAsync(request.Tenant, RunId, new AgentRunCheckpoint
        {
            ExpectedVersion = lease!.Version,
            LeaseFence = lease.Fence,
            NewStatus = AgentRunStatus.Running,
            Step = new AgentRunStepRecord(0, AgentRunStepKind.ModelTurn, time.GetUtcNow()),
            AppendMessages = [new AgentRunMessageSnapshot("assistant", ToolCalls: [call])],
            PendingToolCalls = [call],
            StepsCompleted = 3,
        }, Ct);
        var oldId = DurableAgentRunner.ComputeToolExecutionId(RunId, "call_0");
        Assert.NotNull(await store.MarkToolCallStartedAsync(request.Tenant, RunId, turn!.Version, lease.Fence,
            new AgentRunActiveToolCall("call_0", "book_invoice", args, oldId, time.GetUtcNow()), null, Ct));
        if (selfJournaled)
        {
            var context = new ToolContext("firma", "jan", ToolWriteMode.AutoExecute)
            {
                Items = new Dictionary<string, object?> { [DurableAgentRunner.ExecutionIdContextKey] = oldId },
            };
            await ((AIFunction)toolbox.For(context).Single()).InvokeAsync(new AIFunctionArguments(AgentRunMessageSnapshot.ParseArguments(args)), Ct);
        }
        else
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(args)));
            var claim = await journal.ClaimAsync(new ToolExecutionRequest("firma", oldId, "jan", "book_invoice", "agent-run:1", hash, TimeSpan.FromDays(7)),
                TimeSpan.FromMinutes(2), Ct);
            writes++;
            await journal.CompleteAsync("firma", oldId, claim.Fence!.Value, ToolStoredResult.FromValue(JsonSerializer.Serialize(
                new AgentRunToolJournalOutcome("write:FV-1:10", false, false), AgentRunInternalJson.Default.AgentRunToolJournalOutcome)), Ct);
        }

        await store.ReleaseLeaseAsync(request.Tenant, RunId, lease.Fence, Ct);

        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var resumed = await Runner(host, store, toolbox, journal).ResumeAsync(request.Tenant, RunId, request, Ct);

        Assert.Equal(AgentRunStatus.Completed, resumed.Run.Status);
        Assert.Equal(1, writes);
        Assert.Equal("write:FV-1:10", resumed.Run.Messages.Last(m => m.ToolResults is not null).ToolResults![0].ResultText);
    }

    /// <summary>
    /// The journal holds 64 KiB, and a run by default 64,000 characters, which take up to 6 bytes each in JSON. A long result must not stop the
    /// run after the tool ran; after a crash before the checkpoint it comes back from the journal shortened.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Long_tool_result_with_a_journal_does_not_break_the_run(bool crashBeforeCheckpoint)
    {
        var store = new InMemoryAgentRunStore();
        var journal = new InMemoryToolExecutionJournal();
        var reads = 0;
        var text = new string('é', 20_000);   // fewer than MaxToolResultChars, about 120 KB in JSON
        var toolbox = ReadToolbox(() => reads++, text);
        await using var provider = new FaultyProvider(Recorded(ReadCall), Recorded(FinalText));
        using var host = Host(provider);

        if (crashBeforeCheckpoint)
        {
            var crashing = Runner(host, new CrashOnceOnToolCheckpointStore(store), toolbox, journal);
            await Assert.ThrowsAsync<IOException>(() => crashing.StartOrResumeAsync(Request(), Ct));
        }

        var result = await Runner(host, store, toolbox, journal).StartOrResumeAsync(Request(), Ct);

        Assert.Equal(AgentRunStatus.Completed, result.Run.Status);
        Assert.Null(result.Run.ActiveToolCall);
        Assert.Equal(1, reads);
        var stored = result.Run.Messages.Single(m => m.ToolResults is not null).ToolResults![0].ResultText;
        if (crashBeforeCheckpoint)
        {
            Assert.StartsWith("ééé", stored, StringComparison.Ordinal);
            Assert.EndsWith("…", stored, StringComparison.Ordinal);
            Assert.InRange(stored.Length, 5_000, text.Length - 1);
        }
        else
        {
            Assert.Equal(text, stored);
        }
    }

    /// <summary>
    /// An approval requirement on the tool itself applies in every write mode, also when Toolbox hides it under its own wrapper; after the
    /// approval the tool runs once.
    /// </summary>
    [Theory]
    [InlineData(ToolWriteMode.AutoExecute, true)]
    [InlineData(ToolWriteMode.ReadOnly, false)]
    public async Task Tool_with_an_approval_requirement_waits_for_a_person_in_every_mode(ToolWriteMode mode, bool isWrite)
    {
        var calls = 0;
        AIFunction tool = new ApprovalRequiredAIFunction(WriteFunction(() => calls++));
        var toolbox = isWrite ? new Toolbox().Write(tool, trusted: true) : new Toolbox().Read(tool, trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = Runner(host, new InMemoryAgentRunStore(), toolbox);

        var paused = await runner.StartOrResumeAsync(Request(mode), Ct);
        Assert.Equal(0, calls);
        Assert.Equal(AgentRunStatus.WaitingForApproval, paused.Run.Status);
        Assert.Equal(WriteTool, paused.Run.PendingApproval!.ToolName);

        var done = await runner.ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId,
            new AgentRunApprovalDecision(paused.Run.PendingApproval.ApprovalId, Approved: true), Request(mode), Ct);
        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
        Assert.Equal(1, calls);
    }

    /// <summary>
    /// The write ran and the worker crashed before the checkpoint. When the tool is missing at the resume or the write permission was revoked,
    /// the result is unknown: the model must not be told that there was no write.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Started_write_without_the_tool_or_the_permission_after_a_crash_has_an_unknown_result(bool approvedWrite)
    {
        var store = new InMemoryAgentRunStore();
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++), trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(approvedWrite ? ToolWriteMode.Suggest : ToolWriteMode.AutoExecute);

        var crashing = Runner(host, new CrashOnceOnToolCheckpointStore(store), toolbox);
        if (approvedWrite)
        {
            var paused = await crashing.StartOrResumeAsync(request, Ct);
            Assert.Equal(AgentRunStatus.WaitingForApproval, paused.Run.Status);
            await Assert.ThrowsAsync<IOException>(() => crashing.ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId,
                new AgentRunApprovalDecision(paused.Run.PendingApproval!.ApprovalId, Approved: true), request, Ct));
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => crashing.StartOrResumeAsync(request, Ct));
        }

        Assert.Equal(1, writes);
        var interrupted = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));
        Assert.NotNull(interrupted.ActiveToolCall);

        // The second worker: the approved write loses its permission, and the automatic one does not find the tool in the Toolbox.
        var resumeRequest = approvedWrite
            ? request with
            {
                WritePolicyVerifierAsync = (_, _) =>
                    ValueTask.FromResult<ToolWritePolicySnapshot?>(new ToolWritePolicySnapshot(ToolWriteMode.ReadOnly, "v2")),
            }
            : request;
        var resumed = await Runner(host, store, approvedWrite ? toolbox : new Toolbox()).ResumeAsync("firma", interrupted.RunId, resumeRequest, Ct);

        Assert.Equal((AgentRunStatus.Failed, "ToolExecutionUncertain"), (resumed.Run.Status, resumed.Run.ErrorCode));
        Assert.DoesNotContain(resumed.Run.Messages, m => m.ToolResults is not null);
        Assert.Equal(1, writes);
    }

    /// <summary>
    /// A person's approval of a write also works in AutoExecute with untrusted data: Toolbox holds only automatic writes, and the history must
    /// not claim that a tool ran when it was not called.
    /// </summary>
    [Fact]
    public async Task Approved_write_in_AutoExecute_runs_despite_untrusted_data()
    {
        var calls = 0;
        var toolbox = new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }
            .Write(new ApprovalRequiredAIFunction(WriteFunction(() => calls++)), trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = Runner(host, new InMemoryAgentRunStore(), toolbox);
        var request = Request() with { UntrustedInput = true };

        var paused = await runner.StartOrResumeAsync(request, Ct);
        Assert.Equal(AgentRunStatus.WaitingForApproval, paused.Run.Status);
        Assert.Equal(0, calls);

        var done = await runner.ResolveApprovalAndResumeAsync("firma", "jan", paused.Run.RunId,
            new AgentRunApprovalDecision(paused.Run.PendingApproval!.ApprovalId, Approved: true), request, Ct);

        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
        Assert.Equal(1, calls);
    }

    /// <summary>Without a Toolbox the chat loop would run a function from ChatOptions outside the write mode, approvals and checkpoints.</summary>
    [Fact]
    public async Task Function_in_ChatOptions_without_a_Toolbox_is_refused()
    {
        var writes = 0;
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request(ToolWriteMode.ReadOnly) with { ChatOptions = new ChatOptions { Tools = [WriteFunction(() => writes++)] } };

        await Assert.ThrowsAsync<ArgumentException>(() => Runner(host, new InMemoryAgentRunStore()).StartOrResumeAsync(request, Ct));

        Assert.Equal(0, writes);
    }

    private static AIFunction WriteFunction(Action onCall) => AIFunctionFactory.Create((string pozycja, string ilosc, string uzasadnienie) =>
    {
        onCall();
        return $"done:{pozycja}:{ilosc}";
    }, WriteTool);

    private static Toolbox ReadToolbox(Action onCall, string result) => new Toolbox().Read(AIFunctionFactory.Create((string litera) =>
    {
        onCall();
        return result;
    }, ReadTool), trusted: true);

    private static DurableAgentRunner Runner(ServiceProvider host, IAgentRunStore store, Toolbox? toolbox = null, IToolExecutionJournal? journal = null) =>
        new(host.GetRequiredService<IZiarno>(), store, toolbox, toolJournal: journal);

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static FaultyReply Recorded(string name) => FaultyReply.Body(Fixture(name));

    private static ServiceProvider Host(FaultyProvider provider, bool gemini = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Failover.BreakAfterFailures = 1000;   // these tests count the requests of a failing model
            o.Providers["p"] = gemini
                ? new() { Type = GoogleProvider.GeminiApiType, Endpoint = provider.Url + "v1beta", ApiKey = "test-key" }
                : new() { Type = "Anthropic", Endpoint = provider.Url, ApiKey = "test-key" };
            o.Models["m"] = new() { Provider = "p", Model = gemini ? "gemini-3.6-flash" : "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic().AddGoogle();
        return services.BuildServiceProvider();
    }

    /// <summary>Simulates one crash after the tool ran and before its checkpoint.</summary>
    internal sealed class CrashOnceOnToolCheckpointStore(IAgentRunStore inner) : DelegatingAgentRunStore(inner)
    {
        private int _crashed;

        public override Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (checkpoint.Step.Kind == AgentRunStepKind.ToolCall && Interlocked.CompareExchange(ref _crashed, 1, 0) == 0)
            {
                throw new IOException("Simulated crash after the tool ran and before the checkpoint.");
            }

            return base.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);
        }
    }

    /// <summary>
    /// The tool keeps its own journal, and after a crash the journal does not answer for a moment. The write may be done, so the run stays open and the
    /// next resume asks the journal again, instead of closing the run or telling the model that the write failed.
    /// </summary>
    [Fact]
    public async Task Journal_that_does_not_answer_after_a_crash_leaves_the_started_write_to_the_next_resume()
    {
        var store = new InMemoryAgentRunStore();
        var journal = new BreakingJournal(new InMemoryToolExecutionJournal());
        var writes = 0;
        var toolbox = new Toolbox().Write(WriteFunction(() => writes++).WithJournal(journal, new ToolJournalOptions
        {
            Version = "v1",
            ExecutionId = static (context, _) => (string)context.Items![DurableAgentRunner.ExecutionIdContextKey]!,
            ResultRetention = TimeSpan.FromHours(1),
        }), trusted: true);
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        await Assert.ThrowsAsync<IOException>(() => Runner(host, new CrashOnceOnToolCheckpointStore(store), toolbox).StartOrResumeAsync(Request(), Ct));
        Assert.Equal(1, writes);

        journal.Broken = true;
        await Assert.ThrowsAsync<IOException>(() => Runner(host, store, toolbox).StartOrResumeAsync(Request(), Ct));
        Assert.NotNull(Assert.Single(await store.ListRunsAsync("firma", AgentRunStatus.Running, cancellationToken: Ct)).ActiveToolCall);

        journal.Broken = false;
        var done = await Runner(host, store, toolbox).StartOrResumeAsync(Request(), Ct);
        Assert.Equal((AgentRunStatus.Completed, 1), (done.Run.Status, writes));
        Assert.StartsWith("done:", done.Run.Messages.Last(m => m.ToolResults is not null).ToolResults![0].ResultText, StringComparison.Ordinal);
    }

    private sealed class BreakingJournal(InMemoryToolExecutionJournal inner) : IExistingToolExecutionJournal
    {
        public bool Broken { get; set; }

        private InMemoryToolExecutionJournal Inner => Broken ? throw new IOException("The connection to the database broke.") : inner;

        public Task<ToolExecutionClaim?> ClaimExistingAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default) => Inner.ClaimExistingAsync(request, lease, ct);
        public Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default) => Inner.ClaimAsync(request, lease, ct);
        public Task<bool> ReleaseAsync(string tenant, string id, Guid fence, CancellationToken ct = default) => Inner.ReleaseAsync(tenant, id, fence, ct);
        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string id, string? actor, TimeSpan lease, CancellationToken ct = default) => Inner.ClaimUndoAsync(tenant, id, actor, lease, ct);
        public Task CompleteAsync(string tenant, string id, Guid fence, ToolStoredResult result, CancellationToken ct = default) => Inner.CompleteAsync(tenant, id, fence, result, ct);
        public Task MarkUncertainAsync(string tenant, string id, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default) => Inner.MarkUncertainAsync(tenant, id, fence, failure, ct);
        public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string id, CancellationToken ct = default) => Inner.GetAsync(tenant, id, ct);
        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string id, CancellationToken ct = default) => Inner.GetEventsAsync(tenant, id, ct);
        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => Inner.PurgeResultsAsync(tenant, olderThan, ct);
    }

    /// <summary>The database fails once right after an answer has been paid for: the answer is saved on the second attempt, and the model is not asked again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paid_answer_is_saved_again_after_an_error_of_the_store(bool savedBeforeTheError)
    {
        var inner = new InMemoryAgentRunStore();
        var reads = 0;
        await using var provider = new FaultyProvider(Recorded(ReadCall), Recorded(FinalText));
        using var host = Host(provider);

        var done = await Runner(host, new FailingAnswerStore(inner, savedBeforeTheError), ReadToolbox(() => reads++, "box")).StartOrResumeAsync(Request(), Ct);

        Assert.Equal((AgentRunStatus.Completed, 1), (done.Run.Status, reads));
        Assert.Equal(2, provider.Connections);
        Assert.Equal(done.Run.Steps.Count, done.Run.Steps.Select(s => s.Sequence).Distinct().Count());
    }

    private sealed class FailingAnswerStore(IAgentRunStore inner, bool savedBeforeTheError) : DelegatingAgentRunStore(inner)
    {
        private int _failed;

        public override async Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (checkpoint.Step.Kind == AgentRunStepKind.ToolCall || Interlocked.Increment(ref _failed) % 2 == 0)
            {
                return await base.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);
            }

            if (savedBeforeTheError)
            {
                await base.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);
            }

            throw new IOException("The connection to the database broke.");
        }
    }
}

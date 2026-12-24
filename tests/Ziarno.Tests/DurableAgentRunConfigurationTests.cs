#pragma warning disable ZIARNO033
#pragma warning disable ZIARNO013
using System.Text.Json;
using Ziarno.Agents;
using Ziarno.Testing;
using Ziarno.Tools;
using static Ziarno.Tests.DurableAgentRunSafetyTests;

namespace Ziarno.Tests;

/// <summary>
/// The identity and the protection of a durable run are decided when it is created: a resume neither changes who pays nor lifts a hold on
/// writes. Model responses are recordings served by a local server.
/// </summary>
public sealed class DurableAgentRunConfigurationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The payer is built without the white space at the ends, so it would be somebody else than the owner of the run.</summary>
    [Theory]
    [InlineData(" firma", "jan", null)]
    [InlineData("firma\u00a0", "jan", null)]
    [InlineData("firma", "jan ", null)]
    [InlineData("firma", "jan", " case-1")]
    public async Task Identifier_with_white_space_at_the_ends_is_refused_before_anything_is_charged(string tenant, string? user, string? scope)
    {
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var request = Request() with { Tenant = tenant, User = user, Scope = scope };

        await Assert.ThrowsAsync<ArgumentException>(() => new DurableAgentRunner(Client(host), store).StartOrResumeAsync(request, Ct));

        Assert.Equal(0, provider.Connections);
        Assert.Empty(await store.ListRunsAsync(tenant, cancellationToken: Ct));
    }

    [Theory]
    [InlineData(" firma", "jan", null)]
    [InlineData("firma", "jan ", null)]
    [InlineData("firma", "jan", " case-1")]
    public async Task Saved_run_with_white_space_at_the_ends_of_an_identifier_does_not_resume(string tenant, string? user, string? scope)
    {
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var request = Request() with { Tenant = tenant, User = user, Scope = scope };
        await Create(store, request);

        await Assert.ThrowsAsync<ArgumentException>(() => new DurableAgentRunner(Client(host), store).ResumeAsync(tenant, "r1", request, Ct));

        Assert.Equal(0, provider.Connections);
        Assert.Equal(1, await store.AnonymizeUserAsync(tenant, user!, Ct));   // the store still finds it by the exact identifier
    }

    [Fact]
    public async Task Resume_cannot_add_an_exemption_from_the_write_hold()
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), store, Holding(() => writes++));
        var request = Request() with { UntrustedInput = true };
        await Assert.ThrowsAsync<LlmException>(() => runner.StartOrResumeAsync(request, Ct));
        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ResumeAsync("firma", run.RunId, request with { UntrustedInputExemptTools = [WriteTool] }, Ct));
        Assert.Equal(1, provider.Connections);

        var done = await runner.ResumeAsync("firma", run.RunId, request, Ct);
        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
        Assert.Equal(Toolbox.UntrustedTurnHeldWriteMessage, Assert.Single(done.Run.Messages, m => m.ToolResults is not null).ToolResults![0].ResultText);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Resume_keeps_or_drops_the_exemption_the_run_was_created_with(bool keep, int expected)
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), store, Holding(() => writes++));
        var request = Request() with { UntrustedInput = true, UntrustedInputExemptTools = [WriteTool, "another_tool"] };
        await Assert.ThrowsAsync<LlmException>(() => runner.StartOrResumeAsync(request, Ct));
        var run = Assert.Single(await store.ListRunsAsync("firma", cancellationToken: Ct));

        var done = await runner.ResumeAsync("firma", run.RunId, request with { UntrustedInputExemptTools = keep ? [WriteTool] : null }, Ct);

        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
        Assert.Equal(expected, writes);
    }

    [Fact]
    public async Task Record_saved_without_the_exemptions_has_none()
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var runner = new DurableAgentRunner(Client(host), store, Holding(() => writes++));
        var request = Request() with { UntrustedInput = true };
        await Create(store, request);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ResumeAsync("firma", "r1", request with { UntrustedInputExemptTools = [WriteTool] }, Ct));

        Assert.Equal(AgentRunStatus.Completed, (await runner.ResumeAsync("firma", "r1", request, Ct)).Run.Status);
        Assert.Equal(0, writes);
    }

    /// <summary>The list still belongs to the caller, who changes it after the resume was accepted.</summary>
    [Fact]
    public async Task Exemption_added_to_the_list_during_a_resume_does_not_count()
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        var exempt = new List<string>();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request() with { UntrustedInput = true };
        await Assert.ThrowsAsync<LlmException>(() => new DurableAgentRunner(Client(host), store, Holding(() => writes++)).StartOrResumeAsync(request, Ct));
        var verifier = new ZiarnoContextVerifier((context, _) =>
        {
            exempt.Add(WriteTool);
            return ValueTask.FromResult<ZiarnoContextVerification>(ZiarnoContextVerification.Verified(context));
        });

        var done = await new DurableAgentRunner(Client(host), store, Holding(() => writes++), contextVerifier: verifier)
            .StartOrResumeAsync(request with { UntrustedInputExemptTools = exempt }, Ct);

        Assert.Equal((AgentRunStatus.Completed, 0), (done.Run.Status, writes));
        Assert.Equal(Toolbox.UntrustedTurnHeldWriteMessage, Assert.Single(done.Run.Messages, m => m.ToolResults is not null).ToolResults![0].ResultText);
    }

    /// <summary>The record in the store is not reachable through the lists of a request, a checkpoint or a returned record.</summary>
    [Fact]
    public async Task Lists_of_a_saved_run_cannot_be_changed_from_outside()
    {
        var store = new InMemoryAgentRunStore();
        var call = new AgentRunToolCallSnapshot("c1", "read", "{}");
        var other = call with { ToolName = "changed" };
        var exempt = new List<string> { "read" };
        var calls = new List<AgentRunToolCallSnapshot> { call };
        var results = new List<AgentRunToolResultSnapshot> { new("c1", "saved") };
        AgentRunMessageSnapshot[] Turn() => [new("assistant", ToolCalls: calls), new("tool", ToolResults: results)];
        var initial = Turn();
        var pending = new List<AgentRunToolCallSnapshot> { call };

        await store.CreateOrGetAsync(new AgentRunCreateRequest("r1", "firma", null, null, null, "f", "default", TimeProvider.System.GetUtcNow().AddHours(1), false, initial)
        { UntrustedInputExemptTools = exempt }, Ct);
        var lease = (await store.TryAcquireLeaseAsync("firma", "r1", "w", TimeSpan.FromMinutes(2), Ct))!;
        await store.AppendCheckpointAsync("firma", "r1", new AgentRunCheckpoint
        {
            ExpectedVersion = lease.Version,
            LeaseFence = lease.Fence,
            NewStatus = AgentRunStatus.Running,
            Step = new AgentRunStepRecord(0, AgentRunStepKind.ModelTurn, TimeProvider.System.GetUtcNow()),
            AppendMessages = Turn(),
            PendingToolCalls = pending,
        }, Ct);

        Replace(exempt, "changed");
        Replace(calls, other);
        Replace(results, new AgentRunToolResultSnapshot("c1", "changed"));
        Replace(initial, new AgentRunMessageSnapshot("user", "changed"));
        Replace(pending, other);
        var returned = (await store.GetAsync("firma", "r1", Ct))!;
        Replace(returned.UntrustedInputExemptTools!, "changed");
        Replace(returned.PendingToolCalls, other);
        foreach (var message in returned.Messages)
        {
            Replace(message.ToolCalls ?? [], other);
            Replace(message.ToolResults ?? [], new AgentRunToolResultSnapshot("c1", "changed"));
        }

        Replace(returned.Messages, new AgentRunMessageSnapshot("user", "changed"));

        var saved = (await store.GetAsync("firma", "r1", Ct))!;
        Assert.Equal(["read"], saved.UntrustedInputExemptTools);
        Assert.Equal([call], saved.PendingToolCalls);
        Assert.Equal([call, call], saved.Messages.SelectMany(m => m.ToolCalls ?? []));
        Assert.Equal(["saved", "saved"], saved.Messages.SelectMany(m => m.ToolResults ?? []).Select(r => r.ResultText));
    }

    [Theory]
    [InlineData(UntrustedDataWritePolicy.Allow, GuardFailureMode.Suspicious, InjectionResponse.WarnAndHoldWrites, true)]
    [InlineData(UntrustedDataWritePolicy.HoldWrites, GuardFailureMode.Allow, InjectionResponse.WarnAndHoldWrites, true)]
    [InlineData(UntrustedDataWritePolicy.HoldWrites, GuardFailureMode.Suspicious, InjectionResponse.Warn, true)]
    [InlineData(UntrustedDataWritePolicy.HoldWrites, GuardFailureMode.Suspicious, InjectionResponse.Withhold, true)]
    [InlineData(UntrustedDataWritePolicy.HoldWrites, GuardFailureMode.Suspicious, InjectionResponse.WarnAndHoldWrites, false)]
    public async Task Resume_with_a_Toolbox_that_protects_less_is_refused(
        UntrustedDataWritePolicy untrusted, GuardFailureMode failure, InjectionResponse injection, bool guard)
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request() with { UntrustedInput = true };
        Toolbox Tools(UntrustedDataWritePolicy untrusted, GuardFailureMode failure, InjectionResponse injection, bool guard) =>
            new Toolbox { UntrustedWritePolicy = untrusted, GuardFailure = failure, OnInjection = injection, Guard = guard ? new CleanGuard() : null }
                .Write(WriteFunction(() => writes++), trusted: true);
        var strict = Tools(UntrustedDataWritePolicy.HoldWrites, GuardFailureMode.Suspicious, InjectionResponse.WarnAndHoldWrites, true);
        await Assert.ThrowsAsync<LlmException>(() => new DurableAgentRunner(Client(host), store, strict).StartOrResumeAsync(request, Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new DurableAgentRunner(Client(host), store, Tools(untrusted, failure, injection, guard)).StartOrResumeAsync(request, Ct));
        Assert.Equal(1, provider.Connections);

        Assert.Equal(AgentRunStatus.Completed, (await new DurableAgentRunner(Client(host), store, strict).StartOrResumeAsync(request, Ct)).Run.Status);
        Assert.Equal(0, writes);
    }

    /// <summary>Without a threshold in code the model of the guard may bring its own, also a lower one than any in the code, so the two are never equal.</summary>
    [Theory]
    [InlineData(0.5, 0.9, false)]
    [InlineData(0.5, null, false)]
    [InlineData(null, 0.6, false)]
    [InlineData(null, 0.5, false)]
    [InlineData(null, 0.1, false)]
    [InlineData(null, null, true)]
    [InlineData(0.5, 0.5, true)]
    [InlineData(0.5, 0.4, true)]
    public async Task Resume_with_a_guard_threshold_that_may_be_higher_is_refused(double? created, double? resumed, bool accepted)
    {
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(FinalText));
        using var host = Host(provider);
        await Assert.ThrowsAsync<LlmException>(() => new DurableAgentRunner(Client(host), store, Guarded(created)).StartOrResumeAsync(Request(), Ct));

        var resume = new DurableAgentRunner(Client(host), store, Guarded(resumed)).StartOrResumeAsync(Request(), Ct);

        if (accepted)
        {
            Assert.Equal(AgentRunStatus.Completed, (await resume).Run.Status);
        }
        else
        {
            Assert.Contains("GuardThreshold", (await Assert.ThrowsAsync<InvalidOperationException>(() => resume)).Message, StringComparison.Ordinal);
            Assert.Equal(1, provider.Connections);
        }
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(null)]
    public async Task Record_saved_without_the_guard_threshold_resumes(double? threshold)
    {
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(Recorded(FinalText));
        using var host = Host(provider);
        var saved = JsonSerializer.Deserialize(
            """{"writeMode":"AutoExecute","limits":{},"toolProtection":{"untrustedWritePolicy":"Allow","guardFailure":"Allow","onInjection":"WarnAndHoldWrites","hasGuard":true}}""",
            AgentRunJson.Default.AgentRunPersistedConfiguration)!;
        await Create(store, Request(), saved.ToolProtection);

        var done = await new DurableAgentRunner(Client(host), store, Guarded(threshold)).ResumeAsync("firma", "r1", Request(), Ct);

        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
    }

    [Fact]
    public async Task Resume_with_a_Toolbox_that_protects_more_goes_on()
    {
        var writes = 0;
        var store = new InMemoryAgentRunStore();
        await using var provider = new FaultyProvider(FaultyReply.ServerError(), Recorded(WriteCall), Recorded(FinalText));
        using var host = Host(provider);
        var request = Request() with { UntrustedInput = true };
        await Assert.ThrowsAsync<LlmException>(() => new DurableAgentRunner(Client(host), store, new Toolbox()).StartOrResumeAsync(request, Ct));

        var done = await new DurableAgentRunner(Client(host), store, Holding(() => writes++)).StartOrResumeAsync(request, Ct);

        Assert.Equal(AgentRunStatus.Completed, done.Run.Status);
        Assert.Equal(0, writes);
    }

    /// <summary>What a store with one JSON column saves: the new settings by name, and a record from before them reads as having none.</summary>
    [Fact]
    public void Saved_configuration_keeps_the_exemptions_and_the_protection()
    {
        var created = new AgentRunCreateRequest("r1", "firma", null, null, null, "f", "default", default, false, [])
        {
            UntrustedInputExemptTools = [WriteTool],
            ToolProtection = new(UntrustedDataWritePolicy.HoldWrites, GuardFailureMode.Suspicious, InjectionResponse.WarnAndHoldWrites, HasGuard: true) { GuardThreshold = 0.7 },
        };
        var json = JsonSerializer.Serialize(created.BuildPersistedConfiguration(), AgentRunJson.Default.AgentRunPersistedConfiguration);
        var saved = JsonSerializer.Deserialize(json, AgentRunJson.Default.AgentRunPersistedConfiguration)!;

        Assert.Contains("\"HoldWrites\"", json, StringComparison.Ordinal);
        Assert.Equal([WriteTool], saved.UntrustedInputExemptTools);
        Assert.Equal(created.ToolProtection, saved.ToolProtection);
        Assert.Equal(0.7, saved.ToolProtection!.GuardThreshold);

        var older = JsonSerializer.Deserialize("""{"writeMode":"AutoExecute","limits":{}}""", AgentRunJson.Default.AgentRunPersistedConfiguration)!;
        Assert.Null(older.UntrustedInputExemptTools);
        Assert.Null(older.ToolProtection);
    }

    private static Toolbox Holding(Action onWrite) =>
        new Toolbox { UntrustedWritePolicy = UntrustedDataWritePolicy.HoldWrites }.Write(WriteFunction(onWrite), trusted: true);

    private static Toolbox Guarded(double? threshold) =>
        new Toolbox { OnInjection = InjectionResponse.WarnAndHoldWrites, Guard = new CleanGuard(), GuardThreshold = threshold }.Write(WriteFunction(() => { }), trusted: true);

    /// <summary>Changes the first element when the list allows it, as code that casts a returned list could.</summary>
    private static void Replace<T>(IReadOnlyList<T> list, T value)
    {
        if (list is IList<T> { Count: > 0 } items)
        {
            try
            {
                items[0] = value;
            }
            catch (NotSupportedException)
            {
            }
        }
    }

    /// <summary>A run saved by a worker that knew only the identity, the mode and the limits.</summary>
    private static Task Create(InMemoryAgentRunStore store, AgentRunRequest request, AgentRunToolProtection? protection = null) =>
        store.CreateOrGetAsync(new AgentRunCreateRequest("r1", request.Tenant, request.User, request.Scope, null, request.ComputeFingerprint(), "default",
            TimeProvider.System.GetUtcNow().AddHours(1), request.UntrustedInput, [new AgentRunMessageSnapshot("user", request.Prompt)])
        { WriteMode = request.WriteMode, Limits = request.Limits, ToolProtection = protection }, Ct);

    private sealed class CleanGuard : IInjectionGuard
    {
        public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default) => Task.FromResult(0d);
    }
}

using Microsoft.Extensions.AI;
using Ziarno.Tests.Generated;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

public sealed partial class ToolExecutionTests
{
    private static AIFunctionArguments ArrayArguments(string values) => GeneratedArgumentPreflightTests.Arguments("{\"values\":" + values + "}");

    private static AIFunction ContextualWrite(AIFunction function, IToolExecutionJournal journal, ToolJournalOptions? options = null) =>
        (AIFunction)new Toolbox().Write(function.WithJournal(journal, options ?? Options()), trusted: true).For(Caller).Single();

    [Fact]
    public async Task New_int_array_with_bool_is_rejected_before_a_creating_Claim_without_domain_and_Uncertain()
    {
        var domain = new ShapeTools();
        var journal = new MemoryJournal();
        var function = ContextualWrite(new PreflightTransparent(domain.WriteArrayTool()), journal);

        await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(ArrayArguments("[true]"), Ct).AsTask());

        Assert.Equal(0, domain.Entries);
        Assert.Equal(0, journal.Claims);
        Assert.Equal(1, journal.ExistingClaimCalls); // The atomic check does not create the missing step.
        Assert.Null(journal.Entry);
        Assert.Null(journal.LastFailure);
    }

    [Theory]
    [InlineData("[1,\"2\"]")]
    [InlineData("\"[1,\\\"2\\\"]\"")]
    public async Task Regular_journal_keeps_the_own_binder_conversions_and_the_raw_identity(string values)
    {
        var domain = new ShapeTools();
        var journal = new MemoryJournal();
        var arguments = ArrayArguments(values);
        var rawHash = ToolArgumentsSnapshot.Create(arguments).Hash;
        var normalizedHash = ToolArgumentsSnapshot.Create(ArrayArguments("[1,2]")).Hash;
        var function = ContextualWrite(domain.WriteArrayTool(), journal);

        await function.InvokeAsync(arguments, Ct);

        Assert.Equal([1, 2], Assert.IsType<int[]>(domain.Last));
        Assert.Equal(1, domain.Entries);
        Assert.Equal(1, journal.Claims);
        Assert.Equal(0, journal.ExistingClaimCalls);
        Assert.Equal(rawHash, journal.Entry!.Request.ArgumentsHash);
        Assert.NotEqual(normalizedHash, rawHash);
        Assert.Equal(ToolExecutionState.Succeeded, journal.Entry.State);
    }

    [Fact]
    public async Task Capture_rejects_a_bool_in_an_array_before_a_draft_or_step_is_created()
    {
        var domain = new ShapeTools();
        var journal = new MemoryJournal();
        var box = new Toolbox().Write(domain.WriteArrayTool().WithJournal(journal, Options()), trusted: true);
        var session = DraftSession(box, new DraftClock());
        session.Observer.Begin();
        var failure = await Assert.ThrowsAsync<ToolDraftException>(() => ((AIFunction)session.Tools.Single()).InvokeAsync(ArrayArguments("[true]"), Ct).AsTask());
        session.Observer.End(true);

        Assert.Equal(ToolDraftFailure.Invalid, failure.Reason);
        Assert.Empty(session.Seal());
        Assert.Equal(0, journal.Claims);
        Assert.Equal(0, journal.ExistingClaimCalls);
        Assert.Null(journal.Entry);
        Assert.Equal(0, domain.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Historical_step_over_the_new_budget_allows_only_Replay_or_Recover(bool recover)
    {
        var domain = new ShapeTools();
        var journal = new MemoryJournal();
        var arguments = ArrayArguments("[" + string.Join(',', Enumerable.Repeat("0", 70000)) + "]");
        var recoveries = 0;
        var options = Options() with { Recover = (_, _) => { recoveries++; return ValueTask.FromResult<ToolStoredResult?>(ToolStoredResult.FromValue("history")); } };
        var wrapped = domain.WriteArrayTool().WithJournal(journal, options);
        var request = wrapped.PrepareDraft(Caller, arguments);
        var initial = await journal.ClaimAsync(request, TimeSpan.FromMinutes(1), Ct);
        if (recover) await journal.MarkUncertainAsync(request.Tenant, request.ExecutionId, initial.Fence!.Value, ToolExecutionFailure.PersistenceFailure, Ct);
        else await journal.CompleteAsync(request.Tenant, request.ExecutionId, initial.Fence!.Value, ToolStoredResult.FromValue("history"), Ct);
        var function = (AIFunction)new Toolbox().Write(wrapped, trusted: true).For(Caller).Single();

        Assert.False(domain.WriteArrayTool().PreflightArguments(arguments));
        var result = await function.InvokeAsync(arguments, Ct);

        Assert.Equal("history", result);
        Assert.Equal(0, domain.Entries);
        Assert.Equal(recover ? 1 : 0, recoveries);
        Assert.Equal(2, journal.Claims);
        Assert.Equal(1, journal.ExistingClaimCalls);
        Assert.Equal(ToolExecutionState.Succeeded, journal.Entry!.State);
        Assert.Equal(request.ArgumentsHash, journal.Entry.Request.ArgumentsHash);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Draft_or_Auto_keeps_fresh_auth_and_the_historical_continuation(bool auto, bool recover)
    {
        var clock = new DraftClock();
        var domain = new ShapeTools();
        var journal = new MemoryJournal();
        var recoveries = 0;
        var wrapped = domain.WriteArrayTool().WithJournal(journal, Options() with
        {
            Recover = (_, _) => { recoveries++; return ValueTask.FromResult<ToolStoredResult?>(ToolStoredResult.FromValue("history")); },
        });
        var box = new Toolbox().Write(wrapped, trusted: true);
        var arguments = ArrayArguments("[" + string.Join(',', Enumerable.Repeat("0", 70000)) + "]");
        var draft = LegacyGeneratedDraft(box, wrapped, arguments, clock);
        var request = new ToolExecutionRequest(draft.Tenant, draft.Id, draft.Actor, draft.Tool,
            ToolDraftValues.RequestVersion(draft.Version, draft.SchemaHash), draft.ArgumentsHash, draft.ResultRetention);
        var initial = await journal.ClaimAsync(request, TimeSpan.FromMinutes(1), Ct);
        if (recover) await journal.MarkUncertainAsync(request.Tenant, request.ExecutionId, initial.Fence!.Value, ToolExecutionFailure.PersistenceFailure, Ct);
        else await journal.CompleteAsync(request.Tenant, request.ExecutionId, initial.Fence!.Value, ToolStoredResult.FromValue("history"), Ct);
        var auth = 0;
        ValueTask Authorize(ToolDraftAuthorization authorization, CancellationToken ct) { auth++; return ValueTask.CompletedTask; }

        object? result;
        if (auto)
        {
            var session = box.ForDrafts(Caller, new() { Resource = DraftResource, ExpiresAt = draft.ExpiresAt, TimeProvider = clock, AuthorizeAsync = Authorize });
            session.Observer.Begin();
            result = await ((AIFunction)session.Tools.Single()).InvokeAsync(arguments, Ct);
            session.Observer.End(true);
            Assert.Empty(session.Seal());
        }
        else result = await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, new DraftStore(draft), Authorize, timeProvider: clock, ct: Ct);

        Assert.Equal("history", result);
        Assert.Equal(1, auth);
        Assert.Equal(0, domain.Entries);
        Assert.Equal(recover ? 1 : 0, recoveries);
        Assert.Equal(1, journal.ExistingClaimCalls);
        Assert.Equal(2, journal.Claims);
    }

    [Fact]
    public async Task Legacy_draft_without_history_does_not_get_a_new_Execute()
    {
        var domain = new ShapeTools();
        var journal = new MemoryJournal();
        var wrapped = domain.WriteArrayTool().WithJournal(journal, Options());
        var box = new Toolbox().Write(wrapped, trusted: true);
        var clock = new DraftClock();
        var draft = LegacyGeneratedDraft(box, wrapped, ArrayArguments("[true]"), clock);

        await Assert.ThrowsAsync<ArgumentException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, new DraftStore(draft), DraftAuthorize, timeProvider: clock, ct: Ct));

        Assert.Equal(0, domain.Entries);
        Assert.Equal(0, journal.Claims);
        Assert.Equal(1, journal.ExistingClaimCalls);
        Assert.Null(journal.Entry);
        Assert.Null(journal.LastFailure);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Historical_Recover_requires_fresh_auth_and_after_the_TTL_only_a_draft_can_reach_it(bool auto, bool expired)
    {
        var domain = new ShapeTools();
        var memory = new MemoryJournal();
        var clock = new DraftClock();
        var recoveries = 0;
        var wrapped = domain.WriteArrayTool().WithJournal(memory, Options() with
        {
            Recover = (_, _) => { recoveries++; return ValueTask.FromResult<ToolStoredResult?>(ToolStoredResult.FromValue("history")); },
        });
        var box = new Toolbox().Write(wrapped, trusted: true);
        var arguments = ArrayArguments("[" + string.Join(',', Enumerable.Repeat("0", 70000)) + "]");
        var draft = LegacyGeneratedDraft(box, wrapped, arguments, clock);
        var request = new ToolExecutionRequest(draft.Tenant, draft.Id, draft.Actor, draft.Tool,
            ToolDraftValues.RequestVersion(draft.Version, draft.SchemaHash), draft.ArgumentsHash, draft.ResultRetention);
        var initial = await memory.ClaimAsync(request, TimeSpan.FromMinutes(1), Ct);
        await memory.MarkUncertainAsync(request.Tenant, request.ExecutionId, initial.Fence!.Value, ToolExecutionFailure.PersistenceFailure, Ct);
        var auth = 0;
        async ValueTask Authorize(ToolDraftAuthorization authorization, CancellationToken ct)
        {
            auth++;
            await Task.Yield();
            if (expired) clock.Now = draft.ExpiresAt;
            else throw new UnauthorizedAccessException();
        }
        async Task Execute()
        {
            if (!auto)
            {
                await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, new DraftStore(draft), Authorize, timeProvider: clock, ct: Ct);
                return;
            }
            var session = box.ForDrafts(Caller, new() { Resource = DraftResource, ExpiresAt = draft.ExpiresAt, TimeProvider = clock, AuthorizeAsync = Authorize });
            session.Observer.Begin();
            try { await ((AIFunction)session.Tools.Single()).InvokeAsync(arguments, Ct); }
            finally { session.Observer.End(false); }
        }

        if (expired && !auto)
        {
            // The approval has expired, but the write started in time: its outcome is only read, never written again.
            await Execute();
            Assert.Equal((1, 1, 1, 0), (auth, memory.ExistingClaimCalls, recoveries, domain.Entries));
            Assert.Equal(ToolExecutionState.Succeeded, memory.Entry!.State);
            return;
        }

        if (expired) Assert.Equal(ToolDraftFailure.Expired, (await Assert.ThrowsAsync<ToolDraftException>(Execute)).Reason);
        else await Assert.ThrowsAsync<UnauthorizedAccessException>(Execute);

        Assert.Equal(1, auth);
        Assert.Equal(1, memory.Claims);
        Assert.Equal(0, memory.ExistingClaimCalls);
        Assert.Equal(ToolExecutionState.Uncertain, memory.Entry!.State);
        Assert.Equal(0, domain.Entries);
        Assert.Equal(0, recoveries);
    }

    [Fact]
    public async Task Mismatched_identity_of_a_historical_refusal_still_gives_Conflict()
    {
        var domain = new ShapeTools();
        var memory = new MemoryJournal();
        var wrapped = domain.WriteArrayTool().WithJournal(memory, Options());
        var arguments = ArrayArguments("[true]");
        var request = wrapped.PrepareDraft(Caller, arguments);
        var old = new ToolExecutionRequest(request.Tenant, request.ExecutionId, "other-actor", request.Tool, request.Version, request.ArgumentsHash, request.ResultRetention);
        var initial = await memory.ClaimAsync(old, TimeSpan.FromMinutes(1), Ct);
        await memory.MarkUncertainAsync(old.Tenant, old.ExecutionId, initial.Fence!.Value, ToolExecutionFailure.PersistenceFailure, Ct);
        var function = (AIFunction)new Toolbox().Write(wrapped, trusted: true).For(Caller).Single();

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => function.InvokeAsync(arguments, Ct).AsTask());

        Assert.Equal(ToolExecutionErrorKind.Conflict, error.Kind);
        Assert.Equal(1, memory.Claims);
        Assert.Equal(1, memory.ExistingClaimCalls);
        Assert.Equal(old, memory.Entry!.Request);
        Assert.Equal(0, domain.Entries);
    }

    [Fact]
    public async Task Deleted_history_in_existing_only_does_not_become_a_new_step()
    {
        var domain = new ShapeTools();
        var memory = new MemoryJournal();
        var journal = new ExistingJournalAdapter(memory, (request, lease, ct) =>
        {
            memory.Entry = null; // Deterministic loss of history before the atomic existing-only claim, not an LLM response.
            return memory.ClaimExistingAsync(request, lease, ct);
        });
        var function = ContextualWrite(domain.WriteArrayTool(), journal);

        await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(ArrayArguments("[true]"), Ct).AsTask());

        Assert.Null(memory.Entry);
        Assert.Equal(0, memory.Claims);
        Assert.Equal(0, domain.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_capability_or_invalid_Execute_does_not_call_the_domain(bool invalidCapability)
    {
        var domain = new ShapeTools();
        var memory = new MemoryJournal();
        IToolExecutionJournal journal = invalidCapability
            ? new ExistingJournalAdapter(memory, (request, lease, ct) => Task.FromResult<ToolExecutionClaim?>(new(
                new(request, ToolExecutionState.Running, null, null, false, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null),
                ToolExecutionAction.Execute, Guid.NewGuid())))
            : new JournalAdapter(memory);
        var function = ContextualWrite(domain.WriteArrayTool(), journal);

        await Assert.ThrowsAsync<ArgumentException>(() => function.InvokeAsync(ArrayArguments("[true]"), Ct).AsTask());

        Assert.Equal(0, domain.Entries);
        Assert.Equal(0, memory.Claims);
        Assert.Null(memory.Entry);
    }

    private static ToolDraft LegacyGeneratedDraft(Toolbox box, JournaledAIFunction function, AIFunctionArguments arguments, DraftClock clock)
    {
        // Domain history written by an earlier version, without a model fixture and without changing the raw arguments.
        var snapshot = ToolArgumentsSnapshot.Create(arguments);
        var request = function.PrepareDraft(Caller, arguments);
        return new(ToolDraftValues.ExecutionId(Caller.Tenant, DraftResource, request.ExecutionId), request.ExecutionId,
            Caller.Tenant, Caller.User!, DraftResource, function.Name, request.Version, ToolDraftValues.SchemaHash(function),
            snapshot.Json, snapshot.Hash, request.ResultRetention, clock.Now, clock.Now.AddHours(1),
            new(false, false, false, ToolDraftValues.PolicyHash(box, Caller)));
    }

    private sealed class PreflightTransparent(AIFunction inner) : DelegatingAIFunction(inner);

    private class JournalAdapter(MemoryJournal inner) : IToolExecutionJournal
    {
        public Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default) => inner.ClaimAsync(request, lease, ct);
        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string id, string? actor, TimeSpan lease, CancellationToken ct = default) => inner.ClaimUndoAsync(tenant, id, actor, lease, ct);
        public Task CompleteAsync(string tenant, string id, Guid fence, ToolStoredResult result, CancellationToken ct = default) => inner.CompleteAsync(tenant, id, fence, result, ct);
        public Task MarkUncertainAsync(string tenant, string id, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default) => inner.MarkUncertainAsync(tenant, id, fence, failure, ct);
        public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string id, CancellationToken ct = default) => inner.GetAsync(tenant, id, ct);
        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string id, CancellationToken ct = default) => inner.GetEventsAsync(tenant, id, ct);
        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => inner.PurgeResultsAsync(tenant, olderThan, ct);
    }

    private sealed class ExistingJournalAdapter(MemoryJournal inner, Func<ToolExecutionRequest, TimeSpan, CancellationToken, Task<ToolExecutionClaim?>> existing)
        : JournalAdapter(inner), IExistingToolExecutionJournal
    {
        public Task<ToolExecutionClaim?> ClaimExistingAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default) => existing(request, lease, ct);
    }
}

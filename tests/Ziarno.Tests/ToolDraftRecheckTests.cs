using Microsoft.Extensions.AI;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

public sealed partial class ToolExecutionTests
{
    /// <summary>Authorization can wait for a long time. A draft rejected or replaced by another session in the meantime must not be executed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Draft_rejected_or_replaced_during_authorization_does_not_write(bool replaced)
    {
        var clock = new DraftClock();
        var journal = new MemoryJournal();
        var writes = 0;
        var box = new Toolbox().Write(
            AIFunctionFactory.Create((int value) => { writes++; return value; }, "write", "Synthetic write.").WithJournal(journal, Options()), trusted: true);
        var draft = await CaptureDraftAsync(box, clock, new() { ["value"] = 1 });
        var other = await CaptureDraftAsync(box, clock, new() { ["value"] = 2 });
        Assert.NotEqual(draft.ArgumentsHash, other.ArgumentsHash);
        var store = new DraftStore(draft);

        var error = await Assert.ThrowsAsync<ToolDraftException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, (_, _) =>
        {
            store.Value = replaced ? other : null!;
            return ValueTask.CompletedTask;
        }, timeProvider: clock, ct: Ct));

        Assert.Equal(ToolDraftFailure.NotFound, error.Reason);
        Assert.Equal(0, writes);
        Assert.Equal(0, journal.Claims);
    }

    /// <summary>The arguments of the replacement are the same, but the draft is now held.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Draft_held_during_authorization_does_not_write(bool inMemoryStore)
    {
        var clock = new DraftClock();
        var journal = new MemoryJournal();
        var writes = 0;
        var box = WriteBox(journal, () => writes++);
        var draft = await CaptureDraftAsync(box, clock);
        var held = draft with { Guard = draft.Guard with { Held = true } };
        var plain = new DraftStore(draft);
        var memory = new InMemoryToolDraftStore(clock);
        memory.Save(draft);

        var error = await Assert.ThrowsAsync<ToolDraftException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, inMemoryStore ? memory : plain, (_, _) =>
        {
            plain.Value = held;
            Assert.True(memory.Replace(held));
            return ValueTask.CompletedTask;
        }, timeProvider: clock, ct: Ct));

        Assert.Equal(ToolDraftFailure.NotFound, error.Reason);
        Assert.Equal(0, writes);
        Assert.Equal(0, journal.Claims);
    }

    [Fact]
    public async Task Draft_cannot_be_rejected_replaced_or_saved_again_once_its_execution_has_started()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var writes = 0;
        ToolDraft? draft = null;
        var refused = new List<bool>();
        var journal = new HookedJournal(clock)
        {
            BeforeClaim = () =>
            {
                refused.Add(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft!.Id));
                refused.Add(store.Replace(draft with { Guard = draft.Guard with { Held = true } }));
                refused.Add(store.Save(draft));
            },
        };
        var box = WriteBox(journal, () => writes++, undo: true);
        draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);

        await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct);

        Assert.Equal([false, false, false], refused);
        Assert.Equal(1, writes);
        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));   // also before the application calls MarkExecuted
        await box.UndoDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, ct: Ct);
    }

    [Fact]
    public async Task Draft_can_be_rejected_again_when_its_write_certainly_did_not_run()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var writes = 0;
        var journal = new HookedJournal(clock) { BeforeClaim = () => throw new IOException("the journal cannot be reached") };
        var box = WriteBox(journal, () => writes++);
        var draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);

        await Assert.ThrowsAsync<IOException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct));

        Assert.Null(Assert.Single(await store.ListAsync(Caller.Tenant, Caller.User!, DraftResource, Ct)).StartedAt);
        Assert.True(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task Uncertain_write_keeps_the_draft_started_and_the_next_execution_recovers_it()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var journal = new MemoryJournal { FailComplete = true };
        var writes = 0;
        var box = WriteBox(journal, () => writes++);
        var draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);

        await Assert.ThrowsAsync<ToolExecutionException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct));
        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));

        journal.RecoverNext = true;
        Assert.Equal("recovered", (await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct))?.ToString());
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Release_takes_back_only_its_own_start()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var journal = new HookedJournal(clock);
        var writes = 0;
        var box = WriteBox(journal, () => writes++);
        var draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);
        await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct);

        journal.BeforeClaim = () => throw new IOException("the journal cannot be reached");
        await Assert.ThrowsAsync<IOException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct));

        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));   // the first execution wrote
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Store_starts_only_exactly_the_stored_draft()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var draft = await CaptureDraftAsync(WriteBox(new MemoryJournal(), () => { }), clock);
        Assert.False(await store.TryStartExecutionAsync(draft, Ct));   // missing
        store.Save(draft);

        Assert.False(await store.TryStartExecutionAsync(draft with { ExpiresAt = draft.ExpiresAt.AddMinutes(1) }, Ct));
        Assert.False(await store.TryStartExecutionAsync(draft with { Guard = draft.Guard with { GuardFailed = true } }, Ct));
        Assert.True(await store.TryStartExecutionAsync(draft with { }, Ct));
        Assert.True(await store.TryStartExecutionAsync(draft, Ct));
        await store.ReleaseExecutionAsync(draft, Ct);
        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
        await store.ReleaseExecutionAsync(draft, Ct);
        await store.ReleaseExecutionAsync(draft, Ct);   // one too many changes nothing
        Assert.True(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
        Assert.False(await store.TryStartExecutionAsync(draft, Ct));   // rejected
    }

    /// <summary>A finished draft must outlive its approval window, because the write can still be undone or recovered.</summary>
    [Fact]
    public async Task Started_draft_stays_in_the_store_for_the_undo_window()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var draft = await CaptureDraftAsync(WriteBox(new MemoryJournal(), () => { }), clock);
        store.Save(draft);
        await store.TryStartExecutionAsync(draft, Ct);
        Assert.Equal(clock.Now, Assert.Single(await store.ListAsync(Caller.Tenant, Caller.User!, DraftResource, Ct)).StartedAt);
        await store.FinishExecutionAsync(draft, Ct);

        Assert.Equal(0, store.PurgeExpired(draft.ExpiresAt));
        Assert.Equal(0, store.PurgeExpired(clock.Now + draft.ResultRetention - TimeSpan.FromSeconds(1)));
        Assert.Equal(1, store.PurgeExpired(clock.Now + draft.ResultRetention));
    }

    /// <summary>The journal can answer late. Nothing was written, so nothing may look executed or uncertain, and the user can decide again.</summary>
    [Fact]
    public async Task Draft_that_expires_while_the_journal_answers_does_not_write_and_leaves_no_open_step()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock) { PurgeInterval = TimeSpan.FromDays(30) };
        var writes = 0;
        ToolDraft? draft = null;
        var journal = new HookedJournal(clock) { BeforeClaim = () => clock.Now = draft!.ExpiresAt };
        var box = WriteBox(journal, () => writes++, undo: true);
        draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);

        var error = await Assert.ThrowsAsync<ToolDraftException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct));

        Assert.Equal(ToolDraftFailure.Expired, error.Reason);
        Assert.Equal(0, writes);
        Assert.Null(await box.GetDraftExecutionStateAsync(draft, Caller, Ct));
        Assert.Empty(await journal.GetEventsAsync(Caller.Tenant, draft.Id, Ct));
        Assert.Null(Assert.Single(await store.ListAsync(Caller.Tenant, Caller.User!, DraftResource, Ct)).StartedAt);
        Assert.True(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
    }

    [Fact]
    public async Task Expired_draft_whose_claim_could_not_be_withdrawn_is_uncertain_and_stays_started()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var writes = 0;
        ToolDraft? draft = null;
        var journal = new HookedJournal(clock) { BeforeClaim = () => clock.Now = draft!.ExpiresAt, FailRelease = true };
        var box = WriteBox(journal, () => writes++);
        draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);

        var error = await Assert.ThrowsAsync<ToolExecutionException>(() => box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct));

        Assert.Equal(ToolExecutionErrorKind.Uncertain, error.Kind);
        Assert.Equal(0, writes);
        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
    }

    [Fact]
    public async Task Release_of_an_older_version_does_not_take_back_a_start_of_the_newer_one()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var draft = await CaptureDraftAsync(WriteBox(new MemoryJournal(), () => { }), clock);
        store.Save(draft);
        Assert.True(await store.TryStartExecutionAsync(draft, Ct));
        await store.FinishExecutionAsync(draft, Ct);
        Assert.Equal(1, store.PurgeExpired(draft.ExpiresAt + draft.ResultRetention));
        var newer = draft with { ExpiresAt = draft.ExpiresAt.AddDays(1) };
        store.Save(newer);
        Assert.True(await store.TryStartExecutionAsync(newer, Ct));

        await store.ReleaseExecutionAsync(draft, Ct);

        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
        await store.ReleaseExecutionAsync(newer, Ct);
        Assert.True(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
    }

    /// <summary>The card shows one proposal, and the model has replaced it with another one under the same identifier before the click.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approval_of_a_shown_draft_does_not_run_the_one_that_replaced_it(bool otherTool)
    {
        var clock = new DraftClock();
        var journal = new MemoryJournal();
        var ran = new List<string>();
        AIFunction Tool(string name) =>
            AIFunctionFactory.Create((int value) => { ran.Add($"{name} {value}"); return value; }, name, "Synthetic write.").WithJournal(journal, Options());
        var box = new Toolbox().Write(Tool("write"), trusted: true).Write(Tool("remove"), trusted: true);
        var shown = await CaptureDraftAsync(box, clock, new() { ["value"] = 1 });
        var current = otherTool ? await CaptureDraftAsync(box, clock, new() { ["value"] = 1 }, tool: "remove") : await CaptureDraftAsync(box, clock, new() { ["value"] = 2 });
        Assert.Equal(shown.Id, current.Id);
        Assert.NotEqual(shown.ApprovalHash, current.ApprovalHash);
        var store = new InMemoryToolDraftStore(clock);
        store.Save(shown);
        store.Replace(current);
        Task<object?> Execute(string hash) =>
            box.ExecuteDraftAsync(shown.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, approvalHash: hash, ct: Ct);

        var error = await Assert.ThrowsAsync<ToolDraftException>(() => Execute(shown.ApprovalHash));

        Assert.Equal(ToolDraftFailure.Changed, error.Reason);
        Assert.Empty(ran);
        await Execute(current.ApprovalHash);
        Assert.Equal([otherTool ? "remove 1" : "write 2"], ran);
    }

    /// <summary>A write started in time whose outcome is unknown; the user comes back after the approval window or after a new guard policy.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Started_write_is_recovered_after_the_approval_is_over(bool newPolicy)
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var journal = new InMemoryToolExecutionJournal(clock);
        var writes = 0;
        var box = WriteBox(journal, () => { writes++; throw new IOException("the connection was lost after the write"); });
        var draft = await CaptureDraftAsync(box, clock);
        var untouched = draft with { };
        store.Save(draft);
        Task<object?> Execute(Toolbox by) => by.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct);
        await Assert.ThrowsAsync<ToolExecutionException>(() => Execute(box));
        if (!newPolicy)
        {
            clock.Now = draft.ExpiresAt;
        }

        var later = newPolicy ? WriteBox(journal, () => writes++, onInjection: InjectionResponse.WarnAndHoldWrites) : box;

        Assert.Equal("recovered", (await Execute(later))?.ToString());
        Assert.Equal("recovered", (await Execute(later))?.ToString());   // a replay
        Assert.Equal(1, writes);
        var unknown = await Assert.ThrowsAsync<ToolDraftException>(() => WriteBox(new InMemoryToolExecutionJournal(clock), () => writes++,
            onInjection: newPolicy ? InjectionResponse.WarnAndHoldWrites : InjectionResponse.Warn)
            .ExecuteDraftAsync(untouched.Id, Caller, DraftResource, new DraftStore(untouched), DraftAuthorize, timeProvider: clock, ct: Ct));
        Assert.Equal(newPolicy ? ToolDraftFailure.WrongTool : ToolDraftFailure.Expired, unknown.Reason);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Write_still_running_when_the_turn_breaks_is_listed_as_uncertain()
    {
        var clock = new DraftClock();
        var (started, finish) = (new TaskCompletionSource(), new TaskCompletionSource());
        var box = new Toolbox().Write(AIFunctionFactory.Create(async () => { started.SetResult(); await finish.Task; return "saved"; }, "write", "Synthetic write.")
            .WithJournal(new MemoryJournal(), Options()), trusted: true);
        var session = DraftSession(box, clock, mode: ToolWriteMode.AutoExecute);
        session.Observer.Begin();
        var running = Assert.IsAssignableFrom<AIFunction>(Assert.Single(session.Tools)).InvokeAsync(new(), Ct).AsTask();
        await started.Task.WaitAsync(Ct);

        session.Observer.End(false);

        Assert.True(Assert.Single(session.GetAutoExecuted()).Uncertain);
        finish.SetResult();
        await running;
        var known = Assert.Single(session.GetAutoExecuted());
        Assert.False(known.Uncertain);
        Assert.Equal("saved", known.Result?.ToString());
    }

    /// <summary>The model repeats a finished step and the turn is cancelled: the card keeps the known result and its own arguments.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Interrupted_repetition_does_not_replace_a_known_result(int repeated)
    {
        var clock = new DraftClock();
        var journal = new HookedJournal(clock);
        var box = new Toolbox().Write(AIFunctionFactory.Create((int value) => $"saved {value}", "write", "Synthetic write.").WithJournal(journal, Options()), trusted: true);
        var session = DraftSession(box, clock, mode: ToolWriteMode.AutoExecute);
        session.Observer.Begin();
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(session.Tools));
        await tool.InvokeAsync(new() { ["value"] = 1 }, Ct);
        journal.BeforeClaim = () => throw new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await tool.InvokeAsync(new() { ["value"] = repeated }, Ct));
        session.Observer.End(false);

        var card = Assert.Single(session.GetAutoExecuted());
        Assert.False(card.Uncertain);
        Assert.Equal("saved 1", card.Result?.ToString());
        Assert.Contains("1", card.Draft.ArgumentsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Executed_write_can_be_undone_although_the_same_draft_was_rejected_before()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var box = WriteBox(new MemoryJournal(), () => { }, undo: true);
        var draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);
        Assert.True(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
        var session = DraftSession(box, clock, mode: ToolWriteMode.AutoExecute);
        session.Observer.Begin();
        await Assert.IsAssignableFrom<AIFunction>(Assert.Single(session.Tools)).InvokeAsync(new(), Ct);
        session.Observer.End(true);
        var executed = Assert.Single(session.GetAutoExecuted()).Draft;
        Assert.Equal(draft.Id, executed.Id);

        store.SaveExecuted(executed);

        clock.Now = executed.ExpiresAt;   // it stays for the undo window
        Assert.Equal(0, store.PurgeExpired(clock.Now));
        Assert.False(store.TryReject(Caller.Tenant, Caller.User!, DraftResource, draft.Id));
        Assert.Equal("undone", (await box.UndoDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, ct: Ct))?.ToString());
    }

    [Fact]
    public async Task Undo_may_return_a_stored_result()
    {
        var clock = new DraftClock();
        var store = new InMemoryToolDraftStore(clock);
        var box = new Toolbox().Write(AIFunctionFactory.Create(() => "saved", "write", "Synthetic write.").WithJournal(new MemoryJournal(), Options() with
        {
            Undo = (_, _, _) => ValueTask.FromResult<object?>(ToolStoredResult.FromValue("undone")),
        }), trusted: true);
        var draft = await CaptureDraftAsync(box, clock);
        store.Save(draft);
        await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, timeProvider: clock, ct: Ct);

        Assert.Equal("undone", (await box.UndoDraftAsync(draft.Id, Caller, DraftResource, store, DraftAuthorize, ct: Ct))?.ToString());
    }

    /// <summary>What can be captured can also be executed: both sides count the depth of the arguments in the same way.</summary>
    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public async Task Deeply_nested_arguments_have_one_limit(int depth, bool accepted)
    {
        var clock = new DraftClock();
        var writes = 0;
        var box = new Toolbox().Write(AIFunctionFactory.Create((System.Text.Json.JsonElement value) => { writes++; return "saved"; }, "write", "Synthetic write.")
            .WithJournal(new MemoryJournal(), Options()), trusted: true);
        var value = System.Text.Json.JsonDocument.Parse(new string('[', depth) + "1" + new string(']', depth)).RootElement;
        if (!accepted)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => CaptureDraftAsync(box, clock, new() { ["value"] = value }));
            return;
        }

        var draft = await CaptureDraftAsync(box, clock, new() { ["value"] = value });
        await box.ExecuteDraftAsync(draft.Id, Caller, DraftResource, new DraftStore(draft), DraftAuthorize, timeProvider: clock, ct: Ct);

        Assert.Equal(1, writes);
    }

    private static Toolbox WriteBox(IToolExecutionJournal journal, Action write, bool undo = false, InjectionResponse onInjection = InjectionResponse.Warn) =>
        new Toolbox { OnInjection = onInjection }.Write(AIFunctionFactory.Create(() => { write(); return "saved"; }, "write", "Synthetic write.").WithJournal(journal, Options() with
        {
            Undo = undo ? (_, _, _) => ValueTask.FromResult<object?>("undone") : null,
            Recover = (_, _) => ValueTask.FromResult<ToolStoredResult?>(ToolStoredResult.FromValue("recovered")),
        }), trusted: true);

    /// <summary>The in-memory journal with an action before or after a claim, for example a decision of another session or a lost connection.</summary>
    private sealed class HookedJournal(TimeProvider clock) : IToolExecutionJournal
    {
        private readonly InMemoryToolExecutionJournal _inner = new(clock);
        internal Action? BeforeClaim;
        internal Action? AfterClaim;
        internal bool FailRelease;
        internal TaskCompletionSource? HoldGet;

        public Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            BeforeClaim?.Invoke();
            var claim = _inner.ClaimAsync(request, lease, ct);
            AfterClaim?.Invoke();
            return claim;
        }

        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string executionId, string? actor, TimeSpan lease, CancellationToken ct = default) =>
            _inner.ClaimUndoAsync(tenant, executionId, actor, lease, ct);

        public Task CompleteAsync(string tenant, string executionId, Guid fence, ToolStoredResult result, CancellationToken ct = default) =>
            _inner.CompleteAsync(tenant, executionId, fence, result, ct);

        public Task MarkUncertainAsync(string tenant, string executionId, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default) =>
            _inner.MarkUncertainAsync(tenant, executionId, fence, failure, ct);

        public Task<bool> ReleaseAsync(string tenant, string executionId, Guid fence, CancellationToken ct = default) =>
            FailRelease ? Task.FromException<bool>(new IOException("the journal cannot be reached")) : _inner.ReleaseAsync(tenant, executionId, fence, ct);

        /// <summary>The answer is already read and only its delivery waits.</summary>
        public async Task<ToolExecutionSnapshot?> GetAsync(string tenant, string executionId, CancellationToken ct = default)
        {
            var (answer, hold) = (await _inner.GetAsync(tenant, executionId, ct), HoldGet);
            if (hold is not null)
            {
                await hold.Task.WaitAsync(ct);
            }

            return answer;
        }

        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string executionId, CancellationToken ct = default) =>
            _inner.GetEventsAsync(tenant, executionId, ct);

        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => _inner.PurgeResultsAsync(tenant, olderThan, ct);
    }
}

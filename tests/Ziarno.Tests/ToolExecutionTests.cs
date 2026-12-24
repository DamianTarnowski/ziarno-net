using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>Deterministic rules of the journal and Toolbox without models: the state store is fake, not the LLM's behavior.</summary>
public sealed partial class ToolExecutionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly ToolContext Caller = new("firma-a", "user-a");

    [Fact]
    public void Backend_key_is_stable_and_separates_tenant_step_and_compensation()
    {
        var key = ToolExecutionKeys.Execute("a", "b/c");
        Assert.Equal(key, ToolExecutionKeys.Execute("a", "b/c"));
        Assert.NotEqual(key, ToolExecutionKeys.Execute("a/b", "c"));
        Assert.NotEqual(key, ToolExecutionKeys.Execute("A", "b/c"));
        Assert.NotEqual(key, ToolExecutionKeys.Undo("a", "b/c"));
        Assert.Equal(64, key.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(366)]
    public void Retention_must_be_explicit_positive_and_bounded(int days) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Request(retention: TimeSpan.FromDays(days)));

    [Fact]
    public void Keys_and_version_must_not_contain_control_characters_or_broken_Unicode()
    {
        Assert.ThrowsAny<ArgumentException>(() => ToolExecutionKeys.Execute("firma\n", "step"));
        Assert.ThrowsAny<ArgumentException>(() => ToolExecutionKeys.Undo("firma", new string((char)0xD800, 1)));
        Assert.ThrowsAny<ArgumentException>(() => new ToolExecutionRequest("firma", "step", null, "write", "v1", "ABC", TimeSpan.FromDays(1)));
        Assert.ThrowsAny<ArgumentException>(() => new ToolExecutionRequest("firma", "step", " ", "write", "v1", new('a', 64), TimeSpan.FromDays(1)));
    }

    [Fact]
    public void New_HTTP_correlation_does_not_change_the_step_identity_but_a_user_change_does()
    {
        var one = Request() with { AiOperation = new("http-one", "http") };
        var two = Request() with { AiOperation = new("http-two", "http") };
        Assert.True(one.HasSameIdentity(two));
        Assert.False(one.HasSameIdentity(new("firma-a", "step-1", "inna-osoba", "write", "v1", new('a', 64), TimeSpan.FromDays(1))));
        var json = JsonSerializer.Serialize(one, ExecutionJson.Default.ToolExecutionRequest);
        Assert.Equal(one, JsonSerializer.Deserialize(json, ExecutionJson.Default.ToolExecutionRequest));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("text")]
    [InlineData("json")]
    [InlineData("json-string")]
    [InlineData("json-null")]
    public void Codec_keeps_the_type_of_null_text_and_JsonElement_after_sourcegen_JSON(string shape)
    {
        using var document = JsonDocument.Parse(shape switch { "json-string" => "\"tekst\"", "json-null" => "null", _ => "{\"b\":2,\"a\":\"żółć 🧾\"}" });
        object? value = shape == "null" ? null : shape == "text" ? "tekst\0\nżółć 🧾" : document.RootElement;
        var stored = ToolStoredResult.FromValue(value);
        var json = JsonSerializer.Serialize(stored, ExecutionJson.Default.ToolStoredResult);
        var restored = JsonSerializer.Deserialize(json, ExecutionJson.Default.ToolStoredResult)!.Restore();
        if (value is JsonElement element) Assert.Equal(element.GetRawText(), Assert.IsType<JsonElement>(restored).GetRawText());
        else Assert.Equal(value, restored);
    }

    [Fact]
    public void Codec_rejects_unknown_objects_size_overflow_duplicates_and_invalid_UTF16()
    {
        Assert.Equal(ToolExecutionErrorKind.InvalidResult, Assert.Throws<ToolExecutionException>(() => ToolStoredResult.FromValue(new { value = 1 })).Kind);
        Assert.Throws<ToolExecutionException>(() => ToolStoredResult.FromValue(new string('a', ToolStoredResult.MaxBytes + 1)));
        Assert.Throws<ToolExecutionException>(() => new ToolStoredResult(ToolStoredResultKind.Text, new string((char)0xDC00, 1)));
        Assert.Throws<ToolExecutionException>(() => new ToolStoredResult(ToolStoredResultKind.Json, "{\"x\":1,\"x\":2}"));
        Assert.Throws<ToolExecutionException>(() => new ToolStoredResult((ToolStoredResultKind)0, null));
    }

    [Fact]
    public void Arguments_are_frozen_and_sorted_but_numbers_and_array_order_stay_conservative()
    {
        using var first = JsonDocument.Parse("{\"z\":\"żółć 🧾\",\"n\":1.0,\"a\":[1,2]}");
        using var second = JsonDocument.Parse("{\"a\":[1,2],\"n\":1.0,\"z\":\"\\u017cółć 🧾\"}");
        var args = new AIFunctionArguments { ["x"] = first.RootElement, ["flag"] = true };
        var snapshot = ToolArgumentsSnapshot.Create(args);
        // An independent Python/UTF-8/int32BE vector; a change in STJ escaping does not change it.
        Assert.Equal("e64eadfbf8e96852b5887e56ef15bed5639d1a6e9703addb0bb9656e7a87f309", snapshot.Hash);
        Assert.Equal(snapshot.Hash, ToolArgumentsSnapshot.Create(new() { ["flag"] = true, ["x"] = second.RootElement }).Hash);
        var copy = snapshot.Copy(args);
        args["flag"] = false;
        Assert.True(Assert.IsType<JsonElement>(copy["flag"]).GetBoolean());
        Assert.NotEqual(snapshot.Hash, ToolArgumentsSnapshot.Create(args).Hash);
        Assert.NotEqual(ToolArgumentsSnapshot.Create(new() { ["n"] = JsonNode.Parse("1") }).Hash,
            ToolArgumentsSnapshot.Create(new() { ["n"] = JsonNode.Parse("1.0") }).Hash);
        Assert.NotEqual(ToolArgumentsSnapshot.Create(new() { ["a"] = JsonNode.Parse("[1,2]") }).Hash,
            ToolArgumentsSnapshot.Create(new() { ["a"] = JsonNode.Parse("[2,1]") }).Hash);
    }

    [Fact]
    public void Arguments_do_not_go_through_reflection_and_have_a_limit_and_unambiguous_properties()
    {
        Assert.ThrowsAny<ArgumentException>(() => ToolArgumentsSnapshot.Create(new() { ["x"] = new { value = 1 } }));
        Assert.ThrowsAny<ArgumentException>(() => ToolArgumentsSnapshot.Create(new() { ["x"] = new string('a', ToolArgumentsSnapshot.MaxBytes + 1) }));
        using var duplicate = JsonDocument.Parse("{\"x\":1,\"x\":2}");
        Assert.ThrowsAny<ArgumentException>(() => ToolArgumentsSnapshot.Create(new() { ["x"] = duplicate.RootElement }));
        Assert.ThrowsAny<ArgumentException>(() => ToolArgumentsSnapshot.Create(new() { ["x"] = double.NaN }));
    }

    [Fact]
    public void JsonNode_does_not_hide_reflection_or_replacement_of_invalid_Unicode()
    {
        var invalidText = JsonValue.Create(new string((char)0xD800, 1));
        Assert.ThrowsAny<ArgumentException>(() => ToolArgumentsSnapshot.Create(new() { ["x"] = invalidText }));
        var customValue = JsonValue.Create(new { value = "obiekt aplikacji" });
        Assert.ThrowsAny<ArgumentException>(() => ToolArgumentsSnapshot.Create(new() { ["x"] = customValue }));
        var typed = new JsonObject { ["value"] = JsonValue.Create("żółć 🧾"), ["flag"] = true };
        using var parsed = JsonDocument.Parse("{\"flag\":true,\"value\":\"żółć 🧾\"}");
        Assert.Equal(ToolArgumentsSnapshot.Create(new() { ["x"] = typed }).Hash,
            ToolArgumentsSnapshot.Create(new() { ["x"] = parsed.RootElement }).Hash);
    }

    [Fact]
    public void Journal_is_write_only_and_Suggest_mode_still_requires_MEAI_approval()
    {
        var wrapped = AIFunctionFactory.Create(() => "ok", "write").WithJournal(new MemoryJournal(), Options());
        Assert.Throws<ArgumentException>(() => new Toolbox().Read(wrapped));
        Assert.Throws<ArgumentException>(() => new Toolbox().Read(UntrustedData.AsUntrusted(wrapped)));
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(new Toolbox().Write(wrapped).For(Caller with { Mode = ToolWriteMode.Suggest })));
        Assert.Empty(new Toolbox().Write(wrapped).For(Caller with { Mode = ToolWriteMode.ReadOnly }));
        Assert.IsNotType<ApprovalRequiredAIFunction>(Assert.Single(new Toolbox().Write(wrapped).For(Caller)));
    }

    [Fact]
    public async Task Without_a_trusted_context_or_in_readonly_there_is_not_even_a_claim()
    {
        var journal = new MemoryJournal();
        var wrapped = AIFunctionFactory.Create(() => "ok", "write").WithJournal(journal, Options());
        var missing = await Assert.ThrowsAsync<ToolExecutionException>(() => wrapped.InvokeAsync(new(), Ct).AsTask());
        Assert.Equal(ToolExecutionErrorKind.MissingContext, missing.Kind);
        var readOnly = new AIFunctionArguments { Context = new Dictionary<object, object?> { [ToolContext.Key] = Caller with { Mode = ToolWriteMode.ReadOnly } } };
        var denied = await Assert.ThrowsAsync<ToolExecutionException>(() => wrapped.InvokeAsync(readOnly, Ct).AsTask());
        Assert.Equal(ToolExecutionErrorKind.ReadOnly, denied.Kind);
        Assert.Equal(0, journal.Claims);
    }

    [Fact]
    public async Task Replay_does_not_run_the_write_but_passes_the_current_guard_masking_and_audit()
    {
        var journal = new MemoryJournal();
        var calls = 0;
        var guard = new LocalGuard();
        var audit = new Audit();
        var inner = AIFunctionFactory.Create(() => { calls++; Assert.NotNull(ToolExecutionContext.Current); return "Rachunek PL61 1090 1014 0000 0712 1981 2874"; }, "write");
        var wrapped = inner.WithJournal(journal, Options());
        var tool = (AIFunction)new Toolbox { Guard = guard, MaskPersonalData = true }.Write(wrapped).For(Caller, audit).Single();
        var first = await tool.InvokeAsync(new(), Ct);
        var replay = await tool.InvokeAsync(new(), Ct);
        Assert.Equal(first, replay);
        Assert.Contains("[account]", Assert.IsType<string>(replay), StringComparison.Ordinal);
        Assert.Equal((1, 2, 2), (calls, guard.Calls, audit.Records.Count));
        Assert.All(audit.Records, r => Assert.True(r.Success));
        Assert.Null(ToolExecutionContext.Current);
    }

    [Fact]
    public async Task Replay_uses_up_the_write_limit_and_the_excess_does_not_enter_the_journal()
    {
        var journal = new MemoryJournal();
        var calls = 0;
        var audit = new Audit();
        var function = AIFunctionFactory.Create(() => { calls++; return "Zapisano."; }, "write");
        var tool = (AIFunction)new Toolbox().Write(function.WithJournal(journal, Options()), trusted: true).For(Caller, audit).Single();
        await tool.InvokeAsync(new(), Ct); // An existing confirmed write from an earlier turn.
        var state = new ToolTurnState(new("assistant", MaxRounds: 4, MaxCalls: null, Strict: false, MaxWriteCalls: 1), [tool]);
        var replayArguments = new AIFunctionArguments();
        var excessArguments = new AIFunctionArguments();

        object? replay;
        using (state.AttachInvocation(replayArguments)) replay = await tool.InvokeAsync(replayArguments, Ct);
        object? excess;
        using (state.AttachInvocation(excessArguments)) excess = await tool.InvokeAsync(excessArguments, Ct);

        Assert.Equal("Zapisano.", Assert.IsType<JsonElement>(replay).GetString());
        Assert.Equal(ToolLoopChatClient.WriteLimitNotice, excess);
        Assert.Null(ToolTurnState.From(replayArguments));
        Assert.Null(ToolTurnState.From(excessArguments));
        Assert.Equal(1, state.WriteAttempts);
        Assert.Equal(1, calls);
        Assert.Equal(2, journal.Claims); // The first write and the replay; above the limit there is no Claim.
        Assert.Equal([true, true, false], audit.Records.Select(r => r.AuditInvocationStarted)); // The execution, the replay and the refused write.
    }

    [Fact]
    public async Task Changed_arguments_give_a_conflict_and_the_resolver_cannot_change_the_executed_data()
    {
        var journal = new MemoryJournal();
        var observed = new List<int>();
        var function = AIFunctionFactory.Create((int value) => { observed.Add(value); return value.ToString(); }, "write");
        var options = Options() with { ExecutionId = (_, args) => { args["value"] = 999; return "step-1"; } };
        var tool = (AIFunction)new Toolbox().Write(function.WithJournal(journal, options), trusted: true).For(Caller).Single();
        Assert.Equal("1", Assert.IsType<JsonElement>(await tool.InvokeAsync(new() { ["value"] = 1 }, Ct)).GetString());
        var conflict = await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new() { ["value"] = 2 }, Ct).AsTask());
        Assert.Equal(ToolExecutionErrorKind.Conflict, conflict.Kind);
        Assert.Equal([1], observed);
    }

    [Fact]
    public async Task Uncertain_execution_recovers_the_result_but_never_calls_the_function_again()
    {
        var journal = new MemoryJournal { FailComplete = true };
        var writes = 0;
        var recoveries = 0;
        var function = AIFunctionFactory.Create(() => { writes++; return "task-1"; }, "write");
        var wrapped = function.WithJournal(journal, Options() with
        {
            Recover = (context, _) => { recoveries++; Assert.Equal(ToolExecutionKeys.Execute(Caller.Tenant, "step-1"), context.IdempotencyKey); return ValueTask.FromResult<ToolStoredResult?>(ToolStoredResult.FromValue("task-1")); },
        });
        var tool = (AIFunction)new Toolbox().Write(wrapped, trusted: true).For(Caller).Single();
        Assert.Equal(ToolExecutionErrorKind.Uncertain, (await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new(), Ct).AsTask())).Kind);
        Assert.Equal(ToolExecutionState.Uncertain, journal.Entry!.State);
        journal.RecoverNext = true;
        Assert.Equal("task-1", await tool.InvokeAsync(new(), Ct));
        Assert.Equal((1, 1), (writes, recoveries));
        Assert.Equal(ToolExecutionState.Succeeded, journal.Entry.State);
    }

    [Fact]
    public async Task Unknown_recovery_result_and_unsupported_type_stay_uncertain()
    {
        var journal = new MemoryJournal();
        var calls = 0;
        // The regular factory converts a result object to JsonElement by default. This custom AIFunction really returns it as is.
        var function = new RawFunction(() => { calls++; return new object(); });
        var tool = (AIFunction)new Toolbox().Write(function.WithJournal(journal, Options() with { Recover = (_, _) => ValueTask.FromResult<ToolStoredResult?>(null) }), trusted: true).For(Caller).Single();
        await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new(), Ct).AsTask());
        Assert.Equal(ToolExecutionFailure.OutputUnsupported, journal.LastFailure);
        journal.RecoverNext = true;
        await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new(), Ct).AsTask());
        Assert.Equal(ToolExecutionFailure.RecoveryUnknown, journal.LastFailure);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(ToolExecutionErrorKind.InProgress)]
    [InlineData(ToolExecutionErrorKind.Uncertain)]
    [InlineData(ToolExecutionErrorKind.ResultUnavailable)]
    public async Task Blocked_claim_does_not_run_the_function(ToolExecutionErrorKind reason)
    {
        var journal = new MemoryJournal { BlockedNext = reason };
        var calls = 0;
        var tool = (AIFunction)new Toolbox().Write(AIFunctionFactory.Create(() => { calls++; return "ok"; }, "write")
            .WithJournal(journal, Options()), trusted: true).For(Caller).Single();
        Assert.Equal(reason, (await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new(), Ct).AsTask())).Kind);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Missing_recovery_never_allows_another_write()
    {
        var journal = new MemoryJournal { RecoverNext = true };
        var calls = 0;
        var tool = (AIFunction)new Toolbox().Write(AIFunctionFactory.Create(() => { calls++; return "ok"; }, "write")
            .WithJournal(journal, Options()), trusted: true).For(Caller).Single();
        Assert.Equal(ToolExecutionErrorKind.RecoveryUnavailable,
            (await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new(), Ct).AsTask())).Kind);
        Assert.Equal(0, calls);
        Assert.Equal(ToolExecutionFailure.RecoveryUnknown, journal.LastFailure);
    }

    [Fact]
    public async Task Cancellation_during_the_function_keeps_the_uncertainty_and_a_code_without_the_exception_text()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var journal = new MemoryJournal();
        var function = AIFunctionFactory.Create((CancellationToken ct) => { caller.Cancel(); ct.ThrowIfCancellationRequested(); return "nieosiagalne"; }, "write");
        var tool = (AIFunction)new Toolbox().Write(function.WithJournal(journal, Options()), trusted: true).For(Caller).Single();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync(new(), caller.Token).AsTask());
        Assert.Equal(ToolExecutionState.Uncertain, journal.Entry!.State);
        Assert.Equal(ToolExecutionFailure.Canceled, journal.LastFailure);
    }

    [Fact]
    public async Task Cancellation_after_the_write_does_not_cancel_the_journal_confirmation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var journal = new MemoryJournal();
        var tool = (AIFunction)new Toolbox().Write(AIFunctionFactory.Create(() => { caller.Cancel(); return "done"; }, "write")
            .WithJournal(journal, Options()), trusted: true).For(Caller).Single();
        Assert.Equal("done", Assert.IsType<JsonElement>(await tool.InvokeAsync(new(), caller.Token)).GetString());
        Assert.False(journal.FinalizeWasCanceled);
        Assert.Equal(ToolExecutionState.Succeeded, journal.Entry!.State);
    }

    [Theory]
    [InlineData(ToolWriteMode.AutoExecute)]
    [InlineData(ToolWriteMode.Suggest)]
    public async Task Compensation_runs_on_the_server_in_both_modes_and_has_a_separate_key_and_replay(ToolWriteMode mode)
    {
        var journal = new MemoryJournal();
        var audit = new Audit();
        var undo = 0;
        var wrapped = AIFunctionFactory.Create(() => "task-1", "write").WithJournal(journal, Options() with
        {
            Undo = (context, result, _) => { undo++; Assert.True(context.IsUndo); Assert.Equal("task-1", Assert.IsType<JsonElement>(result.Restore()).GetString()); Assert.Equal(ToolExecutionKeys.Undo(Caller.Tenant, "step-1"), context.IdempotencyKey); return ValueTask.FromResult<object?>("undone"); },
        });
        var tool = (AIFunction)new Toolbox().Write(wrapped, trusted: true).For(Caller).Single();
        await tool.InvokeAsync(new(), Ct);
        Assert.Equal("undone", await wrapped.UndoAsync(Caller with { Mode = mode }, "step-1", audit, Ct));
        Assert.Equal("undone", await wrapped.UndoAsync(Caller with { Mode = mode }, "step-1", audit, Ct));
        Assert.Equal(1, undo);
        Assert.Equal(2, audit.Records.Count);
        Assert.All(audit.Records, r => Assert.True(r.Success && r.Writes && r.Tool == "write:undo"));
        var replay = await Assert.ThrowsAsync<ToolExecutionException>(() => tool.InvokeAsync(new(), Ct).AsTask());
        Assert.Equal(ToolExecutionErrorKind.Undone, replay.Kind);
    }

    [Fact]
    public async Task Uncertain_compensation_uses_only_recoveryUndo_and_a_deleted_result_is_not_a_null_replay()
    {
        var journal = new MemoryJournal();
        var undo = 0;
        var recover = 0;
        var wrapped = AIFunctionFactory.Create(() => "task", "write").WithJournal(journal, Options() with
        {
            Undo = (_, _, _) => { undo++; throw new IOException("response interrupted"); },
            RecoverUndo = (_, _) => { recover++; return ValueTask.FromResult<ToolStoredResult?>(ToolStoredResult.Null); },
        });
        var tool = (AIFunction)new Toolbox().Write(wrapped, trusted: true).For(Caller).Single();
        await tool.InvokeAsync(new(), Ct);
        await Assert.ThrowsAsync<ToolExecutionException>(() => wrapped.UndoAsync(Caller, "step-1", cancellationToken: Ct));
        journal.RecoverUndoNext = true;
        Assert.Null(await wrapped.UndoAsync(Caller, "step-1", cancellationToken: Ct));
        Assert.Equal((1, 1), (undo, recover));
        journal.Entry = journal.Entry! with { UndoResult = null, ResultsPurged = true };
        Assert.Equal(ToolExecutionErrorKind.ResultUnavailable, (await Assert.ThrowsAsync<ToolExecutionException>(() => wrapped.UndoAsync(Caller, "step-1", cancellationToken: Ct))).Kind);
    }

    [Fact]
    public async Task Cancellation_after_compensation_is_granted_does_not_run_its_callback()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var journal = new MemoryJournal();
        var undoCalls = 0;
        var wrapped = AIFunctionFactory.Create(() => "task", "write").WithJournal(journal, Options() with
        {
            Undo = (_, _, _) => { undoCalls++; return ValueTask.FromResult<object?>("undone"); },
        });
        var tool = (AIFunction)new Toolbox().Write(wrapped, trusted: true).For(Caller).Single();
        await tool.InvokeAsync(new(), Ct);
        journal.AfterUndoClaim = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wrapped.UndoAsync(Caller, "step-1", cancellationToken: cancellation.Token));
        Assert.Equal(0, undoCalls);
        Assert.Equal(ToolExecutionState.UndoUncertain, journal.Entry!.State);
        Assert.Equal(ToolExecutionFailure.Canceled, journal.LastFailure);
    }

    private static ToolExecutionRequest Request(TimeSpan? retention = null) => new("firma-a", "step-1", "user-a", "write", "v1", new('a', 64), retention ?? TimeSpan.FromDays(1));
    private static ToolJournalOptions Options() => new() { Version = "v1", ExecutionId = (_, _) => "step-1", ResultRetention = TimeSpan.FromDays(1) };

    private sealed class LocalGuard : IInjectionGuard
    {
        internal int Calls;
        public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(0d); }
    }

    private sealed class Audit : IToolAuditSink
    {
        internal List<ToolAuditRecord> Records { get; } = [];
        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken) { Records.Add(record); return ValueTask.CompletedTask; }
    }

    private sealed class RawFunction(Func<object?> invoke) : AIFunction
    {
        private static readonly JsonElement Schema = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}").RootElement.Clone();
        public override string Name => "write";
        public override string Description => "A custom tool without the factory's default marshalling.";
        public override JsonElement JsonSchema => Schema;
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => ValueTask.FromResult(invoke());
    }

    // Only a deterministic store for the wrapper's rules; SQL and process failure tests need a real PostgreSQL.
    internal sealed class MemoryJournal : IExistingToolExecutionJournal
    {
        private readonly object _existing = new();
        private Guid _fence;
        internal ToolExecutionSnapshot? Entry;
        internal int Claims;
        internal int ExistingClaimCalls;
        internal bool RecoverNext;
        internal bool RecoverUndoNext;
        internal bool FailComplete;
        internal bool FinalizeWasCanceled;
        internal ToolExecutionFailure? LastFailure;
        internal ToolExecutionErrorKind? BlockedNext;
        internal Action? AfterUndoClaim;
        internal Action? AfterClaim;

        public Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            Claims++;
            if (Entry is not null && !Entry.Request.HasSameIdentity(request)) throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
            Entry ??= new(request, ToolExecutionState.Running, null, null, false, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
            if (BlockedNext is { } blocked) return Task.FromResult(new ToolExecutionClaim(Entry, ToolExecutionAction.Blocked, BlockReason: blocked));
            if (Entry.State == ToolExecutionState.Succeeded) return Task.FromResult(new ToolExecutionClaim(Entry, ToolExecutionAction.Replay));
            if (Entry.State is ToolExecutionState.Undoing or ToolExecutionState.Undone or ToolExecutionState.UndoUncertain)
                return Task.FromResult(new ToolExecutionClaim(Entry, ToolExecutionAction.Blocked, BlockReason: ToolExecutionErrorKind.Undone));
            _fence = Guid.NewGuid();
            AfterClaim?.Invoke();
            return Task.FromResult(new ToolExecutionClaim(Entry, RecoverNext ? ToolExecutionAction.Recover : ToolExecutionAction.Execute, _fence));
        }

        public Task<ToolExecutionClaim?> ClaimExistingAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
        {
            lock (_existing)
            {
                ExistingClaimCalls++;
                if (Entry is null) return Task.FromResult<ToolExecutionClaim?>(null);
                if (!Entry.Request.HasSameIdentity(request)) throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
                Claims++;
                if (BlockedNext is { } blocked) return Task.FromResult<ToolExecutionClaim?>(new(Entry, ToolExecutionAction.Blocked, BlockReason: blocked));
                if (Entry.State == ToolExecutionState.Succeeded)
                    return Task.FromResult<ToolExecutionClaim?>(Entry.ResultsPurged
                        ? new(Entry, ToolExecutionAction.Blocked, BlockReason: ToolExecutionErrorKind.ResultUnavailable)
                        : new(Entry, ToolExecutionAction.Replay));
                if (Entry.State is ToolExecutionState.Undoing or ToolExecutionState.Undone or ToolExecutionState.UndoUncertain)
                    return Task.FromResult<ToolExecutionClaim?>(new(Entry, ToolExecutionAction.Blocked, BlockReason: ToolExecutionErrorKind.Undone));
                if (Entry.LeaseExpiresAt > DateTimeOffset.UtcNow)
                    return Task.FromResult<ToolExecutionClaim?>(new(Entry, ToolExecutionAction.Blocked, BlockReason: ToolExecutionErrorKind.InProgress));
                _fence = Guid.NewGuid();
                Entry = Entry with { State = ToolExecutionState.Running, LeaseExpiresAt = DateTimeOffset.UtcNow + lease };
                return Task.FromResult<ToolExecutionClaim?>(new(Entry, ToolExecutionAction.Recover, _fence));
            }
        }

        public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string executionId, string? actor, TimeSpan lease, CancellationToken ct = default)
        {
            if (Entry is null) throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
            if (Entry.ResultsPurged) return Task.FromResult(new ToolExecutionClaim(Entry, ToolExecutionAction.Blocked, BlockReason: ToolExecutionErrorKind.ResultUnavailable));
            if (Entry.State == ToolExecutionState.Undone) return Task.FromResult(new ToolExecutionClaim(Entry, ToolExecutionAction.ReplayUndo));
            Entry = Entry with { State = RecoverUndoNext ? ToolExecutionState.UndoUncertain : ToolExecutionState.Undoing };
            _fence = Guid.NewGuid();
            AfterUndoClaim?.Invoke();
            return Task.FromResult(new ToolExecutionClaim(Entry, RecoverUndoNext ? ToolExecutionAction.RecoverUndo : ToolExecutionAction.Undo, _fence));
        }

        public Task CompleteAsync(string tenant, string executionId, Guid fence, ToolStoredResult result, CancellationToken ct = default)
        {
            FinalizeWasCanceled = ct.IsCancellationRequested;
            if (FailComplete) { FailComplete = false; throw new IOException("the database did not respond"); }
            if (_fence != fence) throw new ToolExecutionException(ToolExecutionErrorKind.LeaseLost);
            Entry = Entry!.State is ToolExecutionState.Undoing or ToolExecutionState.UndoUncertain
                ? Entry with { State = ToolExecutionState.Undone, UndoResult = result }
                : Entry with { State = ToolExecutionState.Succeeded, ExecuteResult = result };
            return Task.CompletedTask;
        }

        public Task MarkUncertainAsync(string tenant, string executionId, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default)
        {
            LastFailure = failure;
            Entry = Entry! with { State = Entry.State is ToolExecutionState.Undoing or ToolExecutionState.UndoUncertain ? ToolExecutionState.UndoUncertain : ToolExecutionState.Uncertain };
            return Task.CompletedTask;
        }
        public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string executionId, CancellationToken ct = default) => Task.FromResult(Entry);
        public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string executionId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ToolExecutionEvent>>([]);
        public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default) => Task.FromResult(0);
    }
}

[JsonSerializable(typeof(ToolExecutionRequest))]
[JsonSerializable(typeof(ToolStoredResult))]
internal sealed partial class ExecutionJson : JsonSerializerContext;

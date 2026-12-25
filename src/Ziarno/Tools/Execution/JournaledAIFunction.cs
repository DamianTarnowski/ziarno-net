using System.Diagnostics;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools.Execution;

/// <summary>
/// A writing tool with a durable execution outcome. Register it through Toolbox.Write; the journal does not replace
/// the idempotency of the target system, application authorization, the data guard or the Suggest approval mechanism.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed class JournaledAIFunction : DelegatingAIFunction
{
    internal static readonly TimeSpan FinalizeTimeout = TimeSpan.FromSeconds(10);

    // Use the same upper bound as a run checkpoint. An earlier deadline or cancellation still wins.
    private static readonly TimeSpan ClaimWindow = TimeSpan.FromMinutes(2);

    internal static Task<ToolExecutionClaim> ClaimNewAsync(IToolExecutionJournal journal, ToolExecutionRequest request, TimeSpan lease,
        CancellationToken cancellationToken, TimeProvider? clock = null) =>
        WaitForClaimAsync(ct => journal.ClaimAsync(request, lease, ct), cancellationToken, clock, async grant =>
        {
            // Only a new, unused grant can be returned. Never release a replay, a recovery or another call's lease.
            if (grant.Action != ToolExecutionAction.Execute || grant.Fence is not { } fence || fence == Guid.Empty
                || !grant.Snapshot.Request.HasSameIdentity(request)) return;

            using var finish = new CancellationTokenSource(FinalizeTimeout, clock ?? TimeProvider.System);
            await journal.ReleaseAsync(request.Tenant, request.ExecutionId, fence, finish.Token).WaitAsync(finish.Token).ConfigureAwait(false);
        });

    internal static Task<ToolExecutionClaim?> ClaimExistingAsync(IExistingToolExecutionJournal journal, ToolExecutionRequest request, TimeSpan lease,
        CancellationToken cancellationToken, TimeProvider? clock = null) =>
        WaitForClaimAsync(ct => journal.ClaimExistingAsync(request, lease, ct), cancellationToken, clock);

    private static async Task<T> WaitForClaimAsync<T>(Func<CancellationToken, Task<T>> start, CancellationToken caller,
        TimeProvider? clock, Func<T, Task>? returnUnused = null)
    {
        caller.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(ClaimWindow, clock ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, caller);
        Task<T>? pending = null;
        try
        {
            pending = start(linked.Token);
            var result = await pending.WaitAsync(linked.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException error) when (linked.IsCancellationRequested)
        {
            if (pending is { IsCompleted: true }) await ObserveLateClaimAsync(pending, returnUnused).ConfigureAwait(false);
            else if (pending is not null) _ = ObserveLateClaimAsync(pending, returnUnused);
            caller.ThrowIfCancellationRequested();
            throw new TimeoutException("The tool journal did not confirm the claim within two minutes.", error);
        }
    }

    private static async Task ObserveLateClaimAsync<T>(Task<T> pending, Func<T, Task>? returnUnused)
    {
        try
        {
            var grant = await pending.ConfigureAwait(false);
            if (returnUnused is not null) await returnUnused(grant).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The caller has returned. If release fails, the journal remains authoritative on the next attempt.
        }
    }
    private readonly IToolExecutionJournal _journal;
    private readonly ToolJournalOptions _options;

    public JournaledAIFunction(AIFunction function, IToolExecutionJournal journal, ToolJournalOptions options) : base(function)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(options);
        ExecutionValues.Metadata(options.Version, nameof(options.Version), 100);
        ArgumentNullException.ThrowIfNull(options.ExecutionId);
        ExecutionValues.Retention(options.ResultRetention);
        ExecutionValues.Lease(options.Lease);
        ExecutionValues.Metadata(function.Name, nameof(function), 64);
        _journal = journal;
        _options = options;
    }

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(JournaledAIFunction) ? this : base.GetService(serviceType, serviceKey);

    /// <summary>Whether <see cref="ToolJournalOptions.Undo"/> configures a compensation procedure for this tool.</summary>
    public bool SupportsUndo => _options.Undo is not null;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var caller = TrustedContext(arguments);
        var snapshot = ToolArgumentsSnapshot.Create(arguments);
        var request = PrepareRequest(caller, snapshot, arguments);
        return await InvokeRequestAsync(caller, request, snapshot, arguments, cancellationToken).ConfigureAwait(false);
    }

    internal ToolExecutionRequest PrepareDraft(ToolContext caller, AIFunctionArguments arguments) =>
        PrepareRequest(caller, ToolArgumentsSnapshot.Create(arguments), arguments);

    /// <summary>State of a draft step in the journal; <c>null</c> when the journal does not know the step. A different argument hash is a conflict.</summary>
    internal async Task<ToolExecutionState?> GetDraftStateAsync(ToolDraft draft, CancellationToken cancellationToken)
    {
        var stored = await _journal.GetAsync(draft.Tenant, draft.Id, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        if (stored.Request.Tool != Name
            || stored.Request.Version != ToolDraftValues.RequestVersion(_options.Version, draft.SchemaHash)
            || stored.Request.User != draft.Actor)
        {
            throw new ToolExecutionException(ToolExecutionErrorKind.WrongTool);
        }

        if (stored.Request.ArgumentsHash != draft.ArgumentsHash)
        {
            throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
        }

        return stored.State;
    }

    internal bool AcceptsDraft(ToolDraft draft) =>
        draft.Tool == Name && draft.Version == _options.Version && draft.ResultRetention == _options.ResultRetention;

    private ToolExecutionRequest PrepareRequest(ToolContext caller, ToolArgumentsSnapshot snapshot, AIFunctionArguments arguments)
    {
        CheckMode(caller);
        // The resolver must not change data whose hash went into the durable identity of the step.
        var executionId = _options.ExecutionId(caller, snapshot.Copy(arguments));
        return new ToolExecutionRequest(caller.Tenant, executionId, caller.User, Name, _options.Version,
            snapshot.Hash, _options.ResultRetention) { AiOperation = AiOperationScope.Current };
    }

    /// <summary>
    /// Runs a sealed draft. <paramref name="onClaim"/> is called before the write can run and whenever an earlier attempt may have written;
    /// without that call this execution certainly wrote nothing. It gets true for a fresh claim, and may then return false to refuse the write
    /// (<see cref="ToolDraftFailure.NotComplete"/>).
    /// </summary>
    internal async ValueTask<object?> InvokeDraftAsync(ToolContext caller, ToolDraft draft, AIFunctionArguments arguments, TimeProvider clock,
        CancellationToken ct, Func<bool, bool>? onClaim = null)
    {
        CheckMode(caller);
        var snapshot = ToolArgumentsSnapshot.Create(arguments);
        var request = new ToolExecutionRequest(caller.Tenant, draft.Id, caller.User, Name, ToolDraftValues.RequestVersion(_options.Version, draft.SchemaHash),
            snapshot.Hash, _options.ResultRetention) { AiOperation = AiOperationScope.Current };
        if (draft.Tenant != caller.Tenant || draft.Actor != caller.User || draft.Tool != Name || draft.Version != _options.Version
            || draft.SchemaHash != ToolDraftValues.SchemaHash(this)
            || draft.ArgumentsHash != snapshot.Hash || draft.ResultRetention != _options.ResultRetention)
            throw new ToolDraftException(ToolDraftFailure.WrongTool);
        return await InvokeRequestAsync(caller, request, snapshot, arguments, ct, clock, draft.ExpiresAt, onClaim).ConfigureAwait(false);
    }

    private async ValueTask<object?> InvokeRequestAsync(ToolContext caller, ToolExecutionRequest request, ToolArgumentsSnapshot snapshot,
        AIFunctionArguments arguments, CancellationToken cancellationToken, TimeProvider? clock = null, DateTimeOffset? expiresAt = null,
        Func<bool, bool>? onClaim = null)
    {
        var accepted = GetService(typeof(GeneratedAIFunction)) is not GeneratedAIFunction
            || ToolArguments.GeneratedReadersAccept(this, new FunctionCallContent("execution", Name, snapshot.Copy(arguments)));
        if (!caller.ResumesStartedCall && clock is not null && clock.GetUtcNow() >= expiresAt!.Value) throw new ToolDraftException(ToolDraftFailure.Expired);
        ToolExecutionClaim claim;
        if (caller.ResumesStartedCall)
        {
            onClaim?.Invoke(false);
            claim = await ClaimStartedAsync(_journal, request, _options.Lease, cancellationToken, clock).ConfigureAwait(false)
                ?? throw new ToolExecutionException(ToolExecutionErrorKind.Uncertain);
        }
        else if (accepted)
        {
            claim = (await BeforeStartAsync(async () => await ClaimNewAsync(_journal, request, _options.Lease, cancellationToken, clock).ConfigureAwait(false)).ConfigureAwait(false))!;
        }
        else
        {
            // No step is created, but exact history written by an earlier version can still be replayed or recovered.
            if (_journal is not IExistingToolExecutionJournal existing) throw InvalidArguments();
            claim = await BeforeStartAsync(() => ClaimExistingAsync(existing, request, _options.Lease, cancellationToken, clock)).ConfigureAwait(false) ?? throw InvalidArguments();
            if (claim.Action == ToolExecutionAction.Execute) throw InvalidArguments(); // Also defends against a faulty capability.
        }
        // The journal may have answered only after the approval window, the turn or the call had ended.
        var fresh = claim.Action == ToolExecutionAction.Execute && claim.Snapshot.Request.HasSameIdentity(request);
        ToolDraftFailure? unused = !fresh ? null
            : clock is not null && clock.GetUtcNow() >= expiresAt!.Value ? ToolDraftFailure.Expired
            : cancellationToken.IsCancellationRequested ? ToolDraftFailure.NotComplete
            : null;
        if (unused is null && onClaim?.Invoke(fresh) == false && fresh) unused = ToolDraftFailure.NotComplete;
        if (unused is { } reason)
        {
            var released = await TryReleaseAsync(claim).ConfigureAwait(false);
            if (!released) onClaim?.Invoke(false);
            if (cancellationToken.IsCancellationRequested)
            {
                var cancelled = new OperationCanceledException(cancellationToken);
                throw released ? ToolStart.Missed(cancelled, this) : cancelled;
            }

            throw released ? new ToolDraftException(reason) : new ToolExecutionException(ToolExecutionErrorKind.Uncertain);
        }
        if (!claim.Snapshot.Request.HasSameIdentity(request)) throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
        return claim.Action switch
        {
            ToolExecutionAction.Replay => Replay(claim.Snapshot.ExecuteResult),
            ToolExecutionAction.Execute => await ExecuteOwnedAsync(claim, caller, snapshot.Copy(arguments), false, cancellationToken).ConfigureAwait(false),
            ToolExecutionAction.Recover => await ExecuteOwnedAsync(claim, caller, null, false, cancellationToken).ConfigureAwait(false),
            ToolExecutionAction.Blocked => throw new ToolExecutionException(claim.BlockReason ?? ToolExecutionErrorKind.Uncertain),
            _ => throw new ToolExecutionException(ToolExecutionErrorKind.Undone),
        };
    }

    /// <summary>A question to the journal about a call that has not started. Its own answer (<see cref="ToolExecutionException"/>) is not a failure.</summary>
    private async Task<ToolExecutionClaim?> BeforeStartAsync(Func<Task<ToolExecutionClaim?>> claim)
    {
        try
        {
            return await claim().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (ToolExecutionException or OutOfMemoryException))
        {
            ToolStart.Missed(ex, this);
            throw;
        }
    }

    /// <summary>Withdraws a claim whose write did not start. False when the journal still has the step, which is then uncertain.</summary>
    private async Task<bool> TryReleaseAsync(ToolExecutionClaim claim)
    {
        if (claim.Fence is not { } fence || fence == Guid.Empty) return false;
        var request = claim.Snapshot.Request;
        try
        {
            using var finalize = new CancellationTokenSource(FinalizeTimeout);
            return await _journal.ReleaseAsync(request.Tenant, request.ExecutionId, fence, finalize.Token).WaitAsync(finalize.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await MarkUncertainAsync(request, fence, ToolExecutionFailure.PersistenceFailure).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// Claim of a call that has already been started. Null means the journal does not know it, or cannot claim only an existing entry
    /// (<see cref="IExistingToolExecutionJournal"/>), so the outcome is unknown and the call must not run again.
    /// </summary>
    internal static async Task<ToolExecutionClaim?> ClaimStartedAsync(
        IToolExecutionJournal journal, ToolExecutionRequest request, TimeSpan lease, CancellationToken cancellationToken, TimeProvider? clock = null)
    {
        var claim = journal is IExistingToolExecutionJournal existing
            ? await ClaimExistingAsync(existing, request, lease, cancellationToken, clock).ConfigureAwait(false)
            : null;
        return claim is { Action: ToolExecutionAction.Execute } ? null : claim;
    }

    private static ArgumentException InvalidArguments() => new("The arguments did not pass the preflight of the generated reader; a new write must not be started.");

    /// <summary>
    /// Server-side compensation, available after application authorization in both write modes. It is not registered as a model tool
    /// and does not force an additional approval. Only RecoverUndo resolves an uncertain compensation.
    /// </summary>
    public Task<object?> UndoAsync(ToolContext context, string executionId, IToolAuditSink? audit = null,
        CancellationToken cancellationToken = default) =>
        UndoCoreAsync(context, executionId, expectedDraft: null, audit, cancellationToken);

    internal Task<object?> UndoDraftAsync(ToolContext context, ToolDraft draft, IToolAuditSink? audit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return UndoCoreAsync(context, draft.Id, draft, audit, cancellationToken);
    }

    private async Task<object?> UndoCoreAsync(ToolContext context, string executionId, ToolDraft? expectedDraft,
        IToolAuditSink? audit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckMode(context);
        ExecutionValues.Metadata(context.Tenant, nameof(context), 200);
        ExecutionValues.Metadata(executionId, nameof(executionId), 128);
        var started = Stopwatch.GetTimestamp();
        var operation = AiOperationScope.Current;
        object? result = null;
        string? error = null;
        try
        {
            if (expectedDraft is not null
                && (expectedDraft.Tenant != context.Tenant
                    || expectedDraft.Actor != context.User
                    || expectedDraft.Tool != Name
                    || expectedDraft.Version != _options.Version
                    || expectedDraft.ResultRetention != _options.ResultRetention))
            {
                throw new ToolDraftException(ToolDraftFailure.WrongTool);
            }

            var stored = await _journal.GetAsync(context.Tenant, executionId, cancellationToken).ConfigureAwait(false)
                ?? throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
            if (expectedDraft is not null)
            {
                if (stored.Request.Tool != Name
                    || stored.Request.Version != ToolDraftValues.RequestVersion(_options.Version, expectedDraft.SchemaHash)
                    || stored.Request.User != context.User
                    || stored.Request.ResultRetention != _options.ResultRetention)
                {
                    throw new ToolExecutionException(ToolExecutionErrorKind.WrongTool);
                }

                if (stored.Request.ArgumentsHash != expectedDraft.ArgumentsHash)
                {
                    throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
                }
            }
            else if (stored.Request.Tool != Name || (stored.Request.Version != _options.Version
                && stored.Request.Version != ToolDraftValues.RequestVersion(_options.Version, ToolDraftValues.SchemaHash(this))) || stored.Request.User != context.User
                || stored.Request.ResultRetention != _options.ResultRetention)
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.WrongTool);
            }

            if (_options.Undo is null) throw new ToolExecutionException(ToolExecutionErrorKind.UndoUnavailable);
            // Never eligible for an undo. Its claim may be withdrawn meanwhile, and ClaimUndoAsync would then take the write that got this identifier next.
            if (stored.State is ToolExecutionState.Running or ToolExecutionState.Uncertain)
                throw new ToolExecutionException(stored.State == ToolExecutionState.Running && !(stored.LeaseExpiresAt <= DateTimeOffset.UtcNow)
                    ? ToolExecutionErrorKind.InProgress : ToolExecutionErrorKind.Uncertain);
            var claim = await _journal.ClaimUndoAsync(context.Tenant, executionId, context.User, _options.Lease, cancellationToken).ConfigureAwait(false);
            if (!claim.Snapshot.Request.HasSameIdentity(stored.Request)) throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
            result = claim.Action switch
            {
                ToolExecutionAction.ReplayUndo => Replay(claim.Snapshot.UndoResult),
                ToolExecutionAction.Undo => await ExecuteOwnedAsync(claim, context, null, true, cancellationToken).ConfigureAwait(false),
                ToolExecutionAction.RecoverUndo => await ExecuteOwnedAsync(claim, context, null, true, cancellationToken).ConfigureAwait(false),
                ToolExecutionAction.Blocked => throw new ToolExecutionException(claim.BlockReason ?? ToolExecutionErrorKind.Uncertain),
                _ => throw new ToolExecutionException(ToolExecutionErrorKind.Uncertain),
            };
            return result;
        }
        catch (ToolDraftException ex) { error = ex.Reason.ToString(); throw; }
        catch (ToolExecutionException ex) { error = ex.Kind.ToString(); throw; }
        catch (OperationCanceledException) { error = nameof(ToolExecutionFailure.Canceled); throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = nameof(ToolExecutionFailure.Thrown); throw; }
        finally
        {
            if (audit is not null)
            {
                var text = error is null ? Agents.AgentRunValidation.Truncate(ToolStoredResult.FromValue(result).Value, 2000) : null;
                var record = new ToolAuditRecord(Name + ":undo", true, context.Tenant, context.User, context.Mode,
                    "{}", text, error is null, error, Stopwatch.GetElapsedTime(started), DateTimeOffset.UtcNow) { AiOperation = operation };
                try
                {
                    using var finalize = new CancellationTokenSource(FinalizeTimeout);
                    await audit.RecordAsync(record, finalize.Token).AsTask().WaitAsync(finalize.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Transition entries in the journal are mandatory. An error of the optional second sink does not repeat the compensation.
                }
            }
        }
    }

    private async Task<object?> ExecuteOwnedAsync(ToolExecutionClaim claim, ToolContext caller, AIFunctionArguments? arguments,
        bool undo, CancellationToken cancellationToken)
    {
        if (claim.Fence is not { } fence || fence == Guid.Empty) throw new ToolExecutionException(ToolExecutionErrorKind.LeaseLost);
        var request = claim.Snapshot.Request;
        var context = new ToolExecutionContext(caller, request,
            undo ? claim.Snapshot.UndoIdempotencyKey : claim.Snapshot.IdempotencyKey, undo);
        var failure = ToolExecutionFailure.Thrown;
        var unavailable = false;
        try
        {
            ToolStoredResult stored;
            using (ToolExecutionContext.Enter(context))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (claim.Action is ToolExecutionAction.Recover or ToolExecutionAction.RecoverUndo)
                {
                    failure = ToolExecutionFailure.RecoveryUnknown;
                    var recover = undo ? _options.RecoverUndo : _options.Recover;
                    if (recover is null)
                    {
                        unavailable = true;
                        throw new ToolExecutionException(ToolExecutionErrorKind.RecoveryUnavailable);
                    }
                    stored = await recover(context, cancellationToken).ConfigureAwait(false)
                        ?? throw new ToolExecutionException(ToolExecutionErrorKind.Uncertain);
                }
                else
                {
                    object? value;
                    if (undo)
                    {
                        var original = claim.Snapshot.ExecuteResult ?? throw new ToolExecutionException(ToolExecutionErrorKind.ResultUnavailable);
                        value = await _options.Undo!(context, original, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        value = await base.InvokeCoreAsync(arguments!, cancellationToken).ConfigureAwait(false);
                    }
                    failure = ToolExecutionFailure.OutputUnsupported;
                    stored = ToolStoredResult.FromValue(value);
                }
            }
            failure = ToolExecutionFailure.PersistenceFailure;
            // The effect has already happened. Cancelling the request must not lose its record or cause a repeated write.
            using (var finalize = new CancellationTokenSource(FinalizeTimeout))
                await _journal.CompleteAsync(request.Tenant, request.ExecutionId, fence, stored, finalize.Token).WaitAsync(finalize.Token).ConfigureAwait(false);
            return stored.Restore();
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && failure != ToolExecutionFailure.PersistenceFailure)
        {
            ToolStart.Happened(ex, this);
            await MarkUncertainAsync(request, fence, ToolExecutionFailure.Canceled).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await MarkUncertainAsync(request, fence, failure).ConfigureAwait(false);
            throw new ToolExecutionException(unavailable ? ToolExecutionErrorKind.RecoveryUnavailable : ToolExecutionErrorKind.Uncertain);
        }
    }

    private async Task MarkUncertainAsync(ToolExecutionRequest request, Guid fence, ToolExecutionFailure failure)
    {
        try
        {
            using var finalize = new CancellationTokenSource(FinalizeTimeout);
            await _journal.MarkUncertainAsync(request.Tenant, request.ExecutionId, fence, failure, finalize.Token).WaitAsync(finalize.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The original Running/Undoing is persisted. Losing contact with the database does not permit repeating the write; the lease will expire.
        }
    }

    private static object? Replay(ToolStoredResult? stored)
    {
        if (stored is null) throw new ToolExecutionException(ToolExecutionErrorKind.ResultUnavailable);
        return stored.Restore();
    }

    private static ToolContext TrustedContext(AIFunctionArguments arguments)
    {
        if (arguments.Context?.TryGetValue(ToolContext.Key, out var value) != true || value is not ToolContext context)
            throw new ToolExecutionException(ToolExecutionErrorKind.MissingContext);
        CheckMode(context);
        return context;
    }

    private static void CheckMode(ToolContext context)
    {
        if (!Enum.IsDefined(context.Mode) || context.Mode == ToolWriteMode.ReadOnly)
            throw new ToolExecutionException(ToolExecutionErrorKind.ReadOnly);
    }
}

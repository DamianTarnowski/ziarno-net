namespace Ziarno.Tools.Execution;

/// <summary>
/// Durable, awaited transitions of a tool step. The implementation saves each transition together with its audit in one transaction.
/// The application checks permissions to the tenant and to undo. Deleting results keeps the identifier and the execution state.
/// </summary>
/// <remarks>
/// <para>
/// A step is one row per tenant and execution identifier. A claim with <see cref="ToolExecutionAction.Execute"/>, <see cref="ToolExecutionAction.Recover"/>,
/// <see cref="ToolExecutionAction.Undo"/> or <see cref="ToolExecutionAction.RecoverUndo"/> gives its caller a lease and a new fence (a random
/// <see cref="Guid"/>, never empty). <see cref="ToolExecutionAction.Replay"/>, <see cref="ToolExecutionAction.ReplayUndo"/> and
/// <see cref="ToolExecutionAction.Blocked"/> own nothing: <see cref="ToolExecutionClaim.Fence"/> is null and the row stays as it is. Only the holder of the
/// current fence may complete the step, mark it uncertain or release it. The claims of one step must be atomic, so that two workers never both get
/// <see cref="ToolExecutionAction.Execute"/>.
/// </para>
/// <para>
/// What <see cref="ClaimAsync"/> returns:
/// <list type="bullet">
/// <item>no row: <see cref="ToolExecutionAction.Execute"/>, and the row becomes <see cref="ToolExecutionState.Running"/>;</item>
/// <item>a row with another identity (<see cref="ToolExecutionRequest.HasSameIdentity"/>): it throws <see cref="ToolExecutionErrorKind.Conflict"/>;</item>
/// <item><see cref="ToolExecutionState.Succeeded"/>: <see cref="ToolExecutionAction.Replay"/>, or <see cref="ToolExecutionAction.Blocked"/> with
/// <see cref="ToolExecutionErrorKind.ResultUnavailable"/> when the results were deleted;</item>
/// <item><see cref="ToolExecutionState.Running"/> with a valid lease: <see cref="ToolExecutionAction.Blocked"/> with
/// <see cref="ToolExecutionErrorKind.InProgress"/>;</item>
/// <item><see cref="ToolExecutionState.Running"/> after its lease, or <see cref="ToolExecutionState.Uncertain"/>:
/// <see cref="ToolExecutionAction.Recover"/> with a new lease and fence, never <see cref="ToolExecutionAction.Execute"/>;</item>
/// <item><see cref="ToolExecutionState.Undoing"/>, <see cref="ToolExecutionState.UndoUncertain"/> or <see cref="ToolExecutionState.Undone"/>:
/// <see cref="ToolExecutionAction.Blocked"/> with <see cref="ToolExecutionErrorKind.Undone"/>.</item>
/// </list>
/// </para>
/// <para>
/// <see cref="InMemoryToolExecutionJournal"/> follows the whole contract and can serve as a model for a durable one.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public interface IToolExecutionJournal
{
    /// <summary>Atomically starts, replays, recovers or refuses a step, by the table in the description of the interface.</summary>
    Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default);

    /// <summary>
    /// The same for undoing. <see cref="ToolExecutionState.Succeeded"/> gives <see cref="ToolExecutionAction.Undo"/> and the state
    /// <see cref="ToolExecutionState.Undoing"/>; <see cref="ToolExecutionState.Undone"/> gives <see cref="ToolExecutionAction.ReplayUndo"/>;
    /// <see cref="ToolExecutionState.Undoing"/> after its lease and <see cref="ToolExecutionState.UndoUncertain"/> give
    /// <see cref="ToolExecutionAction.RecoverUndo"/>. A step that is running or uncertain cannot be undone
    /// (<see cref="ToolExecutionAction.Blocked"/>). When the results were deleted or their retention has ended, <see cref="ToolExecutionState.Succeeded"/>
    /// and <see cref="ToolExecutionState.Undone"/> give <see cref="ToolExecutionAction.Blocked"/> with
    /// <see cref="ToolExecutionErrorKind.ResultUnavailable"/>. A missing row throws <see cref="ToolExecutionErrorKind.NotFound"/>, and another
    /// <paramref name="actor"/> than the user of the step throws <see cref="ToolExecutionErrorKind.Conflict"/>.
    /// </summary>
    Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string executionId, string? actor, TimeSpan lease, CancellationToken ct = default);

    /// <summary>
    /// Saves the result: <see cref="ToolExecutionState.Succeeded"/>, or <see cref="ToolExecutionState.Undone"/> for a claim to undo. Another fence than
    /// the current one throws <see cref="ToolExecutionErrorKind.LeaseLost"/>; an expired lease alone does not, as long as nobody has claimed the step
    /// since. The same result under the same fence again changes nothing; a different one throws <see cref="ToolExecutionErrorKind.Conflict"/>.
    /// When the saved result was deleted or its retention has ended, there is nothing to compare with, so a repetition throws
    /// <see cref="ToolExecutionErrorKind.ResultUnavailable"/>.
    /// </summary>
    Task CompleteAsync(string tenant, string executionId, Guid fence, ToolStoredResult result, CancellationToken ct = default);

    /// <summary>
    /// Records that the outcome is unknown, with the rules of <see cref="CompleteAsync"/> for the fence. A step that is already finished or uncertain stays
    /// as it is, without an error: the caller may not know that its result was saved.
    /// </summary>
    Task MarkUncertainAsync(string tenant, string executionId, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default);

    /// <summary>
    /// Withdraws a fresh claim whose write will not start, as if it had never been made: the row and its events are deleted, and the same request may
    /// be claimed again with <see cref="ToolExecutionAction.Execute"/>. Returns true only when this call deleted the row. In a database it is one
    /// conditional delete: the state is <see cref="ToolExecutionState.Running"/>, <paramref name="fence"/> is the current one, and it comes from
    /// <see cref="ToolExecutionAction.Execute"/>. A step that has ever been recovered may have written, so it is never withdrawn. Otherwise nothing changes
    /// and the result is false.
    /// <para>
    /// A journal without its own version records an uncertain step (<see cref="MarkUncertainAsync"/>), which is safe, but the step then has to be recovered.
    /// </para>
    /// </summary>
    async Task<bool> ReleaseAsync(string tenant, string executionId, Guid fence, CancellationToken ct = default)
    {
        await MarkUncertainAsync(tenant, executionId, fence, ToolExecutionFailure.Canceled, ct).ConfigureAwait(false);
        return false;
    }

    /// <summary>The state of a step without claiming it; null when there is no row.</summary>
    Task<ToolExecutionSnapshot?> GetAsync(string tenant, string executionId, CancellationToken ct = default);

    /// <summary>The transitions of a step from the oldest; empty when there is no row.</summary>
    Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string executionId, CancellationToken ct = default);

    /// <summary>
    /// Deletes the results of finished steps last changed before <paramref name="olderThan"/> and returns their number. The rows stay, because
    /// without them the same step could run again.
    /// </summary>
    Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default);
}

/// <summary>
/// Optional atomic claim of an existing step only. Never creates a row and never returns Execute.
/// A missing row gives null; an existing one must have exactly the same identity, and Replay, Recover or Blocked are allowed.
/// Lets history continue after validation is tightened, without opening a write after a concurrent deletion of the history.
/// Result retention keeps the step identifier; this capability does not change its rules.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public interface IExistingToolExecutionJournal : IToolExecutionJournal
{
    Task<ToolExecutionClaim?> ClaimExistingAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default);
}

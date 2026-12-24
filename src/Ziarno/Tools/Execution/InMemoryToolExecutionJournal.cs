using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Tools.Execution;

/// <summary>
/// In-memory execution journal of writing tools (<see cref="IExistingToolExecutionJournal"/>), intended
/// only for development, samples and tests without a database. Keeps the full state
/// machine, leases with <see cref="Guid"/> tokens, recovery after a lease expires, <c>Undo</c> compensation and
/// result retention, like a durable journal, but loses its entries on a process restart (including the <c>Running</c> and
/// <c>Uncertain</c> states). In production use a journal backed by a durable store.
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed class InMemoryToolExecutionJournal(TimeProvider? timeProvider = null) : IExistingToolExecutionJournal
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<JournalKey, Entry> _entries = new();
    private long _nextSequence;

    public Task<ToolExecutionClaim> ClaimAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var claim = ClaimCore(request, lease, allowCreate: true)
            ?? throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
        return Task.FromResult(claim);
    }

    public Task<ToolExecutionClaim?> ClaimExistingAsync(ToolExecutionRequest request, TimeSpan lease, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ClaimCore(request, lease, allowCreate: false));
    }

    public Task<ToolExecutionClaim> ClaimUndoAsync(string tenant, string executionId, string? actor, TimeSpan lease, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckKeys(tenant, executionId);
        if (actor is not null)
        {
            ExecutionValues.Metadata(actor, nameof(actor), 200);
        }

        ExecutionValues.Lease(lease);

        lock (_sync)
        {
            if (!_entries.TryGetValue(new JournalKey(tenant, executionId), out var entry))
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
            }

            if (!string.Equals(entry.Snapshot.Request.User, actor, StringComparison.Ordinal))
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
            }

            var now = _clock.GetUtcNow();
            ExpireIfNeeded(entry, now);

            ToolExecutionClaim claim;
            if (entry.Snapshot.State == ToolExecutionState.Undone)
            {
                claim = entry.Snapshot.ResultsPurged
                    ? Block(entry, ToolExecutionErrorKind.ResultUnavailable)
                    : new ToolExecutionClaim(entry.Snapshot, ToolExecutionAction.ReplayUndo);
            }
            else if (entry.Snapshot.State == ToolExecutionState.Succeeded)
            {
                claim = entry.Snapshot.ResultsPurged
                    ? Block(entry, ToolExecutionErrorKind.ResultUnavailable)
                    : Take(entry, ToolExecutionState.Undoing, ToolExecutionAction.Undo, lease, now);
            }
            else if (entry.Snapshot.State is ToolExecutionState.Undoing or ToolExecutionState.UndoUncertain)
            {
                claim = entry.Snapshot.LeaseExpiresAt is { } until && until > now
                    ? Block(entry, ToolExecutionErrorKind.InProgress)
                    : Take(entry, ToolExecutionState.Undoing, ToolExecutionAction.RecoverUndo, lease, now);
            }
            else
            {
                claim = Block(
                    entry,
                    entry.Snapshot.State == ToolExecutionState.Running && entry.Snapshot.LeaseExpiresAt > now
                        ? ToolExecutionErrorKind.InProgress
                        : ToolExecutionErrorKind.Uncertain);
            }

            return Task.FromResult(claim);
        }
    }

    public Task CompleteAsync(string tenant, string executionId, Guid fence, ToolStoredResult result, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckKeys(tenant, executionId);
        CheckFence(fence);
        ArgumentNullException.ThrowIfNull(result);
        var validatedResult = new ToolStoredResult(result.Kind, result.Value);

        lock (_sync)
        {
            if (!_entries.TryGetValue(new JournalKey(tenant, executionId), out var entry))
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
            }

            if (entry.Fence != fence)
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.LeaseLost);
            }

            var now = _clock.GetUtcNow();
            ExpireIfNeeded(entry, now);

            var undo = entry.Snapshot.State is ToolExecutionState.Undoing or ToolExecutionState.UndoUncertain or ToolExecutionState.Undone;
            if (entry.Snapshot.State is ToolExecutionState.Succeeded or ToolExecutionState.Undone)
            {
                if (entry.Snapshot.ResultsPurged)
                {
                    throw new ToolExecutionException(ToolExecutionErrorKind.ResultUnavailable);
                }

                if ((undo ? entry.Snapshot.UndoResult : entry.Snapshot.ExecuteResult) != validatedResult)
                {
                    throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
                }

                return Task.CompletedTask;
            }

            var state = undo ? ToolExecutionState.Undone : ToolExecutionState.Succeeded;
            var expiresAt = now + entry.Snapshot.Request.ResultRetention;
            entry.Snapshot = entry.Snapshot with
            {
                State = state,
                ExecuteResult = undo ? entry.Snapshot.ExecuteResult : validatedResult,
                UndoResult = undo ? validatedResult : null,
                LeaseExpiresAt = null,
                ResultExpiresAt = expiresAt,
                UpdatedAt = now,
            };
            AddEvent(entry, ToolExecutionEventKind.Completed, failure: null, now);
            return Task.CompletedTask;
        }
    }

    public Task MarkUncertainAsync(string tenant, string executionId, Guid fence, ToolExecutionFailure failure, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckKeys(tenant, executionId);
        CheckFence(fence);
        if (!Enum.IsDefined(failure))
        {
            throw new ArgumentOutOfRangeException(nameof(failure));
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(new JournalKey(tenant, executionId), out var entry))
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.NotFound);
            }

            if (entry.Fence != fence)
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.LeaseLost);
            }

            if (entry.Snapshot.State is ToolExecutionState.Succeeded
                or ToolExecutionState.Undone
                or ToolExecutionState.Uncertain
                or ToolExecutionState.UndoUncertain)
            {
                return Task.CompletedTask;
            }

            var state = entry.Snapshot.State == ToolExecutionState.Undoing
                ? ToolExecutionState.UndoUncertain
                : ToolExecutionState.Uncertain;
            var now = _clock.GetUtcNow();
            entry.Snapshot = entry.Snapshot with
            {
                State = state,
                LeaseExpiresAt = null,
                UpdatedAt = now,
            };
            AddEvent(entry, ToolExecutionEventKind.Uncertain, failure, now);
            return Task.CompletedTask;
        }
    }

    public Task<bool> ReleaseAsync(string tenant, string executionId, Guid fence, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckKeys(tenant, executionId);
        CheckFence(fence);
        var key = new JournalKey(tenant, executionId);
        lock (_sync)
        {
            // Only the first claim of a step is an Execute; every later transition adds an event.
            return Task.FromResult(_entries.TryGetValue(key, out var entry) && entry.Fence == fence
                && entry.Snapshot.State == ToolExecutionState.Running && entry.Events.Count == 1 && _entries.Remove(key));
        }
    }

    public Task<ToolExecutionSnapshot?> GetAsync(string tenant, string executionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckKeys(tenant, executionId);

        lock (_sync)
        {
            if (!_entries.TryGetValue(new JournalKey(tenant, executionId), out var entry))
            {
                return Task.FromResult<ToolExecutionSnapshot?>(null);
            }

            ExpireIfNeeded(entry, _clock.GetUtcNow());
            return Task.FromResult<ToolExecutionSnapshot?>(entry.Snapshot);
        }
    }

    public Task<IReadOnlyList<ToolExecutionEvent>> GetEventsAsync(string tenant, string executionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CheckKeys(tenant, executionId);

        lock (_sync)
        {
            if (!_entries.TryGetValue(new JournalKey(tenant, executionId), out var entry))
            {
                return Task.FromResult<IReadOnlyList<ToolExecutionEvent>>([]);
            }

            return Task.FromResult<IReadOnlyList<ToolExecutionEvent>>([.. entry.Events]);
        }
    }

    public Task<int> PurgeResultsAsync(string tenant, DateTimeOffset olderThan, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        var cutoff = olderThan.ToUniversalTime();

        lock (_sync)
        {
            var candidates = _entries.Values
                .Where(e => string.Equals(e.Snapshot.Request.Tenant, tenant, StringComparison.Ordinal)
                    && e.Snapshot.State is ToolExecutionState.Succeeded or ToolExecutionState.Undone
                    && !e.Snapshot.ResultsPurged
                    && e.Snapshot.UpdatedAt < cutoff)
                .OrderBy(e => e.Snapshot.Request.ExecutionId, StringComparer.Ordinal)
                .ToList();

            var now = _clock.GetUtcNow();
            foreach (var entry in candidates)
            {
                Purge(entry, now);
            }

            return Task.FromResult(candidates.Count);
        }
    }

    private ToolExecutionClaim? ClaimCore(ToolExecutionRequest request, TimeSpan lease, bool allowCreate)
    {
        var validatedRequest = ValidateAndCloneRequest(request);
        ExecutionValues.Lease(lease);
        var key = new JournalKey(validatedRequest.Tenant, validatedRequest.ExecutionId);

        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            if (!_entries.TryGetValue(key, out var entry))
            {
                if (!allowCreate)
                {
                    return null;
                }

                var fence = Guid.NewGuid();
                var expiresAt = now + lease;
                var snapshot = new ToolExecutionSnapshot(
                    validatedRequest,
                    ToolExecutionState.Running,
                    ExecuteResult: null,
                    UndoResult: null,
                    ResultsPurged: false,
                    ResultExpiresAt: null,
                    CreatedAt: now,
                    UpdatedAt: now,
                    LeaseExpiresAt: expiresAt);
                entry = new Entry(snapshot, fence);
                AddEvent(entry, ToolExecutionEventKind.Claimed, failure: null, now);
                _entries[key] = entry;
                return new ToolExecutionClaim(snapshot, ToolExecutionAction.Execute, fence);
            }

            if (!entry.Snapshot.Request.HasSameIdentity(validatedRequest))
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.Conflict);
            }

            ExpireIfNeeded(entry, now);

            if (entry.Snapshot.State == ToolExecutionState.Succeeded)
            {
                return entry.Snapshot.ResultsPurged
                    ? Block(entry, ToolExecutionErrorKind.ResultUnavailable)
                    : new ToolExecutionClaim(entry.Snapshot, ToolExecutionAction.Replay);
            }

            if (entry.Snapshot.State is ToolExecutionState.Undoing or ToolExecutionState.Undone or ToolExecutionState.UndoUncertain)
            {
                return Block(entry, ToolExecutionErrorKind.Undone);
            }

            if (entry.Snapshot.LeaseExpiresAt is { } until && until > now)
            {
                return Block(entry, ToolExecutionErrorKind.InProgress);
            }

            return Take(entry, ToolExecutionState.Running, ToolExecutionAction.Recover, lease, now);
        }
    }

    private ToolExecutionClaim Take(
        Entry entry,
        ToolExecutionState state,
        ToolExecutionAction action,
        TimeSpan lease,
        DateTimeOffset now)
    {
        var fence = Guid.NewGuid();
        var expiresAt = now + lease;
        var leaseExpired = entry.Snapshot.LeaseExpiresAt <= now;   // null after MarkUncertainAsync: no lease was left to expire
        entry.Fence = fence;
        entry.Snapshot = entry.Snapshot with
        {
            State = state,
            LeaseExpiresAt = expiresAt,
            UpdatedAt = now,
        };
        var failure = leaseExpired && action is ToolExecutionAction.Recover or ToolExecutionAction.RecoverUndo
            ? ToolExecutionFailure.LeaseExpired
            : (ToolExecutionFailure?)null;
        AddEvent(entry, ToolExecutionEventKind.Claimed, failure, now);
        return new ToolExecutionClaim(entry.Snapshot, action, fence);
    }

    private void ExpireIfNeeded(Entry entry, DateTimeOffset now)
    {
        if (!entry.Snapshot.ResultsPurged
            && entry.Snapshot.State is ToolExecutionState.Succeeded or ToolExecutionState.Undone
            && entry.Snapshot.ResultExpiresAt <= now)
        {
            Purge(entry, now);
        }
    }

    private void Purge(Entry entry, DateTimeOffset now)
    {
        entry.Snapshot = entry.Snapshot with
        {
            ExecuteResult = null,
            UndoResult = null,
            ResultsPurged = true,
            UpdatedAt = now,
        };
        AddEvent(entry, ToolExecutionEventKind.Purged, failure: null, now);
    }

    private void AddEvent(Entry entry, ToolExecutionEventKind kind, ToolExecutionFailure? failure, DateTimeOffset now)
    {
        var seq = ++_nextSequence;
        entry.Events.Add(new ToolExecutionEvent(seq, entry.Snapshot.State, kind, failure, now));
    }

    private static ToolExecutionClaim Block(Entry entry, ToolExecutionErrorKind reason) =>
        new(entry.Snapshot, ToolExecutionAction.Blocked, BlockReason: reason);

    private static void CheckKeys(string tenant, string id)
    {
        ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        ExecutionValues.Metadata(id, nameof(id), 128);
    }

    private static void CheckFence(Guid fence)
    {
        if (fence == Guid.Empty)
        {
            throw new ArgumentException("The lease token is missing.", nameof(fence));
        }
    }

    private static ToolExecutionRequest ValidateAndCloneRequest(ToolExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var validated = new ToolExecutionRequest(
            request.Tenant,
            request.ExecutionId,
            request.User,
            request.Tool,
            request.Version,
            request.ArgumentsHash,
            request.ResultRetention)
        {
            AiOperation = request.AiOperation,
        };

        if (validated.AiOperation is { } operation && string.Equals(operation.ParentId, operation.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException("The operation is its own parent.", nameof(request));
        }

        return validated;
    }

    private readonly record struct JournalKey(string Tenant, string Id);

    private sealed class Entry(ToolExecutionSnapshot snapshot, Guid fence)
    {
        public ToolExecutionSnapshot Snapshot { get; set; } = snapshot;

        public Guid Fence { get; set; } = fence;

        public List<ToolExecutionEvent> Events { get; } = [];
    }
}

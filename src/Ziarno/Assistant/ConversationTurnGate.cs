using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Assistant;

/// <summary>
/// Conversation key for <see cref="ConversationTurnGate"/>, isolated by tenant and user.
/// All three components are required and compared exactly (Ordinal), so two different tenants or two users
/// with the same conversation identifier (for example <c>default</c>) never block each other.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record ConversationTurnKey
{
    public const int MaxPartChars = 128;

    public ConversationTurnKey(string tenant, string user, string conversationId)
    {
        Tenant = ValidatePart(tenant, nameof(tenant));
        User = ValidatePart(user, nameof(user));
        ConversationId = ValidatePart(conversationId, nameof(conversationId));
    }

    public string Tenant { get; }

    public string User { get; }

    public string ConversationId { get; }

    /// <summary>Builds a conversation key from a trusted screen owner (<see cref="AssistantScreenOwner"/>).</summary>
    public static ConversationTurnKey FromOwner(AssistantScreenOwner owner, string conversationId)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (owner.IsEmpty || string.IsNullOrWhiteSpace(owner.Tenant) || string.IsNullOrWhiteSpace(owner.User))
        {
            throw new ArgumentException("The session owner must specify both the tenant (Tenant) and the user (User).", nameof(owner));
        }

        return new ConversationTurnKey(owner.Tenant, owner.User, conversationId);
    }

    public bool Equals(ConversationTurnKey? other) =>
        other is not null
        && string.Equals(Tenant, other.Tenant, StringComparison.Ordinal)
        && string.Equals(User, other.User, StringComparison.Ordinal)
        && string.Equals(ConversationId, other.ConversationId, StringComparison.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Tenant, StringComparer.Ordinal);
        hash.Add(User, StringComparer.Ordinal);
        hash.Add(ConversationId, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    internal static string ValidatePart(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (AssistantScreenRules.ContainsDisallowedChars(value))
        {
            throw new ArgumentException("A conversation key component contains disallowed control or hidden characters or unpaired surrogates.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxPartChars)
        {
            throw new ArgumentException($"A conversation key component must have 1 to {MaxPartChars} characters.", paramName);
        }

        return trimmed;
    }
}

/// <summary>Result of an attempt to start a turn in <see cref="ConversationTurnGate"/>.</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public enum ConversationTurnGateStatus
{
    /// <summary>The turn was acquired; the caller must dispose <see cref="ConversationTurnAcquireResult.Lease"/>.</summary>
    Acquired = 1,

    /// <summary>Another turn is already active in this conversation (for example a double click or a second window).</summary>
    Busy = 2,

    /// <summary>
    /// The revision expected by the client request is out of date or is missing from the current server state/process memory
    /// (fail-closed: after a restart or a buffer clear, pass the current revision from the database in <c>currentServerRevision</c>).
    /// </summary>
    StaleRevision = 3,

    /// <summary>The gate was disposed (<see cref="ConversationTurnGate.Dispose"/>).</summary>
    Disposed = 4,
}

/// <summary>Settings of <see cref="ConversationTurnGate"/>.</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record ConversationTurnGateOptions
{
    public static readonly TimeSpan DefaultMaxLeaseDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinLeaseDuration = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxAllowedLeaseDuration = TimeSpan.FromHours(24);
    public const int DefaultMaxTrackedRevisions = 10_000;
    public const int MinTrackedRevisions = 16;
    public const int MaxAllowedTrackedRevisions = 1_000_000;

    /// <summary>
    /// Maximum time an active conversation lock is held, measured with a monotonic clock (<see cref="TimeProvider"/>).
    /// It protects against blocking the conversation indefinitely if the caller does not release the lease after a failure.
    /// </summary>
    public TimeSpan MaxLeaseDuration { get; init; } = DefaultMaxLeaseDuration;

    /// <summary>
    /// Maximum number of recent conversation revisions kept in process memory (the least recently updated are evicted:
    /// LRU by last committed revision, so memory does not leak).
    /// </summary>
    public int MaxTrackedRevisions { get; init; } = DefaultMaxTrackedRevisions;

    internal void Validate()
    {
        if (MaxLeaseDuration < MinLeaseDuration || MaxLeaseDuration > MaxAllowedLeaseDuration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxLeaseDuration),
                MaxLeaseDuration,
                $"MaxLeaseDuration must be between {MinLeaseDuration} and {MaxAllowedLeaseDuration}.");
        }

        if (MaxTrackedRevisions < MinTrackedRevisions || MaxTrackedRevisions > MaxAllowedTrackedRevisions)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxTrackedRevisions),
                MaxTrackedRevisions,
                $"MaxTrackedRevisions must be in the range [{MinTrackedRevisions}, {MaxAllowedTrackedRevisions}].");
        }
    }
}

/// <summary>Result of a call to <see cref="ConversationTurnGate.TryAcquire"/>.</summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed record ConversationTurnAcquireResult
{
    internal ConversationTurnAcquireResult(
        ConversationTurnGateStatus status,
        ConversationTurnLease? lease,
        string? currentRevision,
        TimeSpan? activeElapsed)
    {
        Status = status;
        Lease = lease;
        CurrentRevision = currentRevision;
        ActiveElapsed = activeElapsed;
    }

    public ConversationTurnGateStatus Status { get; }

    /// <summary>Active turn lease; non-null only when <see cref="Status"/> == <see cref="ConversationTurnGateStatus.Acquired"/>.</summary>
    public ConversationTurnLease? Lease { get; }

    /// <summary>
    /// Last known conversation revision (<see langword="null"/> when the conversation has no committed revision yet or
    /// <c>currentServerRevision</c> was not passed after a restart or a process memory clear).
    /// </summary>
    public string? CurrentRevision { get; }

    /// <summary>How long the active turn that blocks entry has been running (only with <see cref="ConversationTurnGateStatus.Busy"/>).</summary>
    public TimeSpan? ActiveElapsed { get; }

    [MemberNotNullWhen(true, nameof(Lease))]
    public bool IsAcquired => Status == ConversationTurnGateStatus.Acquired && Lease is not null;
}

/// <summary>
/// Single-use lease of an exclusive turn in <see cref="ConversationTurnGate"/>.
/// After the answer is saved, call <see cref="TryComplete"/> or <see cref="Complete"/> with the new conversation revision;
/// on an error or cancellation, <see cref="Dispose"/> alone releases the lock without changing the revision, so the user can ask again.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class ConversationTurnLease : IDisposable, IAsyncDisposable
{
    private readonly ConversationTurnGate _gate;
    private int _released;

    internal ConversationTurnLease(ConversationTurnGate gate, ConversationTurnKey key, long leaseId, string? observedRevision)
    {
        _gate = gate;
        Key = key;
        LeaseId = leaseId;
        ObservedRevision = observedRevision;
    }

    public ConversationTurnKey Key { get; }

    public long LeaseId { get; }

    public string? ObservedRevision { get; }

    public bool IsActive => Volatile.Read(ref _released) == 0 && _gate.IsLeaseCurrent(Key, LeaseId);

    /// <summary>
    /// Atomically ends the turn and optionally stores <paramref name="newRevision"/> as the current conversation revision.
    /// Returns <see langword="true"/> when the lease was still valid (not expired, not cleared by
    /// <see cref="ConversationTurnGate.ClearRevision"/>/<see cref="ConversationTurnGate.ClearUser"/> and not taken over by
    /// a newer turn); returns <see langword="false"/> when a late or repeated call was safely ignored.
    /// A validation error of <paramref name="newRevision"/> throws <see cref="ArgumentException"/> without releasing the lease,
    /// so a <c>using</c> block still releases the lock safely on exit.
    /// </summary>
    public bool TryComplete(string? newRevision = null)
    {
        string? validatedRevision = null;
        if (newRevision is not null)
        {
            validatedRevision = ConversationTurnGate.ValidateRevision(newRevision, nameof(newRevision));
        }

        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return false;
        }

        return _gate.Release(Key, LeaseId, commitRevision: true, validatedRevision);
    }

    /// <summary>
    /// Ends the turn and optionally stores <paramref name="newRevision"/> as the current conversation revision (shortcut for
    /// <see cref="TryComplete"/> without checking the result).
    /// </summary>
    public void Complete(string? newRevision = null) => _ = TryComplete(newRevision);

    /// <summary>Releases the turn lock without changing the last committed conversation revision (for example on a provider error or cancellation).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _gate.Release(Key, LeaseId, commitRevision: false, newRevision: null);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// In-process concurrency gate for turns.
/// It guarantees at most one active model turn per conversation (<see cref="ConversationTurnKey"/>) and rejects concurrent
/// calls (<see cref="ConversationTurnGateStatus.Busy"/>) and outdated or unverified retries
/// (<see cref="ConversationTurnGateStatus.StaleRevision"/>) before the application sends a request to the LLM.
/// It expires abandoned locks automatically with a monotonic clock (<see cref="TimeProvider"/>) in amortized O(1) time
/// and bounds the number of remembered revisions with an LRU buffer.
/// </summary>
[Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class ConversationTurnGate : IDisposable
{
    private readonly Lock _lock = new();
    private readonly ConversationTurnGateOptions _options;
    private readonly TimeProvider _time;
    private readonly Dictionary<ConversationTurnKey, LinkedListNode<ActiveLeaseEntry>> _active = new();
    private readonly LinkedList<ActiveLeaseEntry> _activeOrder = new();
    private readonly Dictionary<ConversationTurnKey, LinkedListNode<RevisionEntry>> _revisions = new();
    private readonly LinkedList<RevisionEntry> _revisionOrder = new();
    private long _lastObservedTimestamp;
    private bool _hasObservedTimestamp;
    private long _nextLeaseId;
    private bool _disposed;

    public ConversationTurnGate(ConversationTurnGateOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options is null ? new ConversationTurnGateOptions() : options with { };
        _options.Validate();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Number of currently active (unexpired) conversation turns.</summary>
    public int ActiveTurns
    {
        get
        {
            lock (_lock)
            {
                if (_disposed || _active.Count == 0)
                {
                    return 0;
                }

                PurgeExpiredActiveLocked(_time.GetTimestamp());
                return _active.Count;
            }
        }
    }

    /// <summary>Number of recent conversation revisions kept in the gate's buffer.</summary>
    public int TrackedRevisions
    {
        get
        {
            lock (_lock)
            {
                return _revisions.Count;
            }
        }
    }

    /// <summary>
    /// Tries to acquire the exclusive turn for <paramref name="key"/>.
    /// When <paramref name="currentServerRevision"/> is given (for example fresh state from the database), it takes precedence over the
    /// process cache. When <paramref name="expectedRevision"/> is given, the comparison is exact (Ordinal) and fail-closed:
    /// if neither the server revision nor the process cache is known (for example after a restart or a buffer clear), it returns
    /// <see cref="ConversationTurnGateStatus.StaleRevision"/> with <c>CurrentRevision == null</c>.
    /// </summary>
    /// <remarks>
    /// A revision read from the database before this call may be older than a turn that has just ended, and the gate cannot tell that from
    /// history that the application rolled back on purpose. So read the revision once more after the turn is acquired and compare it with
    /// <paramref name="expectedRevision"/>; when they differ, dispose the lease and answer as for a stale revision. Give a new conversation an
    /// explicit first revision too: without <paramref name="expectedRevision"/> a repeated request is not recognized.
    /// </remarks>
    public ConversationTurnAcquireResult TryAcquire(
        ConversationTurnKey key,
        string? expectedRevision = null,
        string? currentServerRevision = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var validatedExpected = expectedRevision is null ? null : ValidateRevision(expectedRevision, nameof(expectedRevision));
        var validatedServer = currentServerRevision is null ? null : ValidateRevision(currentServerRevision, nameof(currentServerRevision));

        lock (_lock)
        {
            if (_disposed)
            {
                return new ConversationTurnAcquireResult(ConversationTurnGateStatus.Disposed, null, null, null);
            }

            var now = _time.GetTimestamp();
            PurgeExpiredActiveLocked(now);

            string? remembered = _revisions.TryGetValue(key, out var revNode) ? revNode.Value.Revision : null;
            var effectiveRevision = validatedServer ?? remembered;

            if (_active.TryGetValue(key, out var existingNode))
            {
                if (!IsExpiredLocked(existingNode.Value, now, out var elapsed))
                {
                    return new ConversationTurnAcquireResult(ConversationTurnGateStatus.Busy, null, effectiveRevision, elapsed);
                }

                RemoveActiveNodeLocked(key, existingNode);
            }

            // Fail-closed: an explicitly required expectedRevision must exactly match the current revision (also when none is in memory).
            if (validatedExpected is not null
                && !string.Equals(validatedExpected, effectiveRevision, StringComparison.Ordinal))
            {
                return new ConversationTurnAcquireResult(ConversationTurnGateStatus.StaleRevision, null, effectiveRevision, null);
            }

            var leaseId = ++_nextLeaseId;
            var activeNode = _activeOrder.AddLast(new ActiveLeaseEntry(key, leaseId, now, SuppressRevisionCommit: false));
            _active[key] = activeNode;
            var lease = new ConversationTurnLease(this, key, leaseId, effectiveRevision);
            return new ConversationTurnAcquireResult(ConversationTurnGateStatus.Acquired, lease, effectiveRevision, null);
        }
    }

    /// <summary>
    /// Removes the remembered revision of a single conversation (for example after a "New conversation" action).
    /// If a turn is in flight for this key, its exclusive lock is kept until the turn ends, but the turn can no longer
    /// store its old revision through <see cref="ConversationTurnLease.TryComplete"/>.
    /// </summary>
    public void ClearRevision(ConversationTurnKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_lock)
        {
            if (_revisions.Remove(key, out var node))
            {
                _revisionOrder.Remove(node);
            }

            if (_active.TryGetValue(key, out var activeNode))
            {
                activeNode.Value = activeNode.Value with { SuppressRevisionCommit = true };
            }
        }
    }

    /// <summary>
    /// Removes all remembered revisions and active leases of the given user in the given tenant (GDPR / account deletion),
    /// so that a turn in flight leaves no data in memory and cannot restore a revision after the account is cleared.
    /// Returns the number of unique conversation keys removed from the gate.
    /// </summary>
    public int ClearUser(string tenant, string user)
    {
        var cleanTenant = ConversationTurnKey.ValidatePart(tenant, nameof(tenant));
        var cleanUser = ConversationTurnKey.ValidatePart(user, nameof(user));

        lock (_lock)
        {
            HashSet<ConversationTurnKey>? removedKeys = null;
            List<ConversationTurnKey>? revToRemove = null;
            foreach (var key in _revisions.Keys)
            {
                if (string.Equals(key.Tenant, cleanTenant, StringComparison.Ordinal)
                    && string.Equals(key.User, cleanUser, StringComparison.Ordinal))
                {
                    (revToRemove ??= []).Add(key);
                    (removedKeys ??= new HashSet<ConversationTurnKey>()).Add(key);
                }
            }

            if (revToRemove is not null)
            {
                foreach (var key in revToRemove)
                {
                    if (_revisions.Remove(key, out var node))
                    {
                        _revisionOrder.Remove(node);
                    }
                }
            }

            List<ConversationTurnKey>? activeToRemove = null;
            foreach (var key in _active.Keys)
            {
                if (string.Equals(key.Tenant, cleanTenant, StringComparison.Ordinal)
                    && string.Equals(key.User, cleanUser, StringComparison.Ordinal))
                {
                    (activeToRemove ??= []).Add(key);
                    (removedKeys ??= new HashSet<ConversationTurnKey>()).Add(key);
                }
            }

            if (activeToRemove is not null)
            {
                foreach (var key in activeToRemove)
                {
                    if (_active.TryGetValue(key, out var activeNode))
                    {
                        RemoveActiveNodeLocked(key, activeNode);
                    }
                }
            }

            return removedKeys?.Count ?? 0;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _active.Clear();
            _activeOrder.Clear();
            _revisions.Clear();
            _revisionOrder.Clear();
        }
    }

    internal bool IsLeaseCurrent(ConversationTurnKey key, long leaseId)
    {
        lock (_lock)
        {
            if (_disposed || !_active.TryGetValue(key, out var node) || node.Value.LeaseId != leaseId)
            {
                return false;
            }

            return !IsExpiredLocked(node.Value, _time.GetTimestamp(), out _);
        }
    }

    internal bool Release(ConversationTurnKey key, long leaseId, bool commitRevision, string? newRevision)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return false;
            }

            // Checking LeaseId guarantees that an expired or cleared lease never releases or overwrites a newer turn.
            if (!_active.TryGetValue(key, out var node) || node.Value.LeaseId != leaseId)
            {
                return false;
            }

            var entry = node.Value;
            RemoveActiveNodeLocked(key, node);

            // Fail-closed: a lease past MaxLeaseDuration (even before the next request arrives) or after ClearRevision does not commit a revision.
            if (IsExpiredLocked(entry, _time.GetTimestamp(), out _) || entry.SuppressRevisionCommit)
            {
                return false;
            }

            if (commitRevision && newRevision is not null)
            {
                RememberRevisionLocked(key, newRevision);
            }

            return true;
        }
    }

    private bool IsExpiredLocked(ActiveLeaseEntry entry, long now, out TimeSpan elapsed)
    {
        elapsed = _time.GetElapsedTime(entry.AcquiredTimestamp, now);
        return elapsed < TimeSpan.Zero || elapsed >= _options.MaxLeaseDuration;
    }

    private void RemoveActiveNodeLocked(ConversationTurnKey key, LinkedListNode<ActiveLeaseEntry> node)
    {
        _active.Remove(key);
        _activeOrder.Remove(node);
    }

    private void RememberRevisionLocked(ConversationTurnKey key, string revision)
    {
        if (_revisions.TryGetValue(key, out var existingNode))
        {
            _revisionOrder.Remove(existingNode);
            existingNode.Value = new RevisionEntry(key, revision);
            _revisionOrder.AddLast(existingNode);
            return;
        }

        while (_revisions.Count >= _options.MaxTrackedRevisions && _revisionOrder.First is { } oldest)
        {
            _revisionOrder.RemoveFirst();
            _revisions.Remove(oldest.Value.Key);
        }

        var node = _revisionOrder.AddLast(new RevisionEntry(key, revision));
        _revisions[key] = node;
    }

    private void PurgeExpiredActiveLocked(long now)
    {
        var clockMovedBackward = _hasObservedTimestamp && now < _lastObservedTimestamp;
        _lastObservedTimestamp = now;
        _hasObservedTimestamp = true;

        if (_activeOrder.Count == 0)
        {
            return;
        }

        if (clockMovedBackward)
        {
            var current = _activeOrder.First;
            while (current is not null)
            {
                var next = current.Next;
                if (IsExpiredLocked(current.Value, now, out _))
                {
                    RemoveActiveNodeLocked(current.Value.Key, current);
                }

                current = next;
            }

            return;
        }

        // The _activeOrder queue is monotonic in acquisition time, so expired entries are always at the front (amortized O(1)).
        while (_activeOrder.First is { } oldest)
        {
            if (!IsExpiredLocked(oldest.Value, now, out _))
            {
                break;
            }

            RemoveActiveNodeLocked(oldest.Value.Key, oldest);
        }
    }

    internal static string ValidateRevision(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (AssistantScreenRules.ContainsDisallowedChars(value))
        {
            throw new ArgumentException("The conversation revision contains disallowed control or hidden characters or unpaired surrogates.", paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > ConversationTurnKey.MaxPartChars)
        {
            throw new ArgumentException($"The conversation revision must have 1 to {ConversationTurnKey.MaxPartChars} characters.", paramName);
        }

        return trimmed;
    }

    private readonly record struct ActiveLeaseEntry(
        ConversationTurnKey Key,
        long LeaseId,
        long AcquiredTimestamp,
        bool SuppressRevisionCommit);

    private readonly record struct RevisionEntry(ConversationTurnKey Key, string Revision);
}

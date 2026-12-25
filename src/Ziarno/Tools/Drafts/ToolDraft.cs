using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Tools.Execution;

namespace Ziarno.Tools;

/// <summary>An explicit resource captured in the server callback, e.g. a project and its ID; it does not come from the model's arguments.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraftResource(string Kind, string Id);

/// <summary>Final verdict of the turn and the hash of its policy. The hash detects data inconsistency; it does not replace authorization.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraftGuard(bool InjectionDetected, bool GuardFailed, bool Held, string PolicyHash);

/// <summary>
/// Sealed draft from the application's trusted store. Id binds the resource and the BaseExecutionId of the WithJournal resolver in a separate namespace.
/// Arguments may contain personal data: the application decides on access and retention. Never execute a DTO received in client JSON.
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraft(
    string Id, string BaseExecutionId, string Tenant, string Actor, ToolDraftResource Resource,
    string Tool, string Version, string SchemaHash, string ArgumentsJson, string ArgumentsHash,
    TimeSpan ResultRetention, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, ToolDraftGuard Guard)
{
    /// <summary>
    /// The individual proposal, including when its content and time match another one. Store it with the draft.
    /// An absent value preserves earlier drafts. The execution identifier stays the same.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProposalId { get; init; }

    /// <summary>
    /// Digest of what the user approves: the tool, its version and schema, the arguments, and when the proposal was made (<see cref="CreatedAt"/> to the
    /// millisecond). A later proposal under the same <see cref="Id"/> has another one, also with the same arguments, so send it with the card and pass it
    /// back to <see cref="Toolbox.ExecuteDraftAsync"/>. Saving or loading a draft does not change it.
    /// </summary>
    public string ApprovalHash => ToolDraftValues.ApprovalHash(this);

    /// <summary>
    /// Reads the 64-character draft identifier from the temporary message returned to the model in a <c>Suggest</c> turn.
    /// Serves only to link a call block in the UI with the sealed draft in the server store, never as proof of authorization.
    /// </summary>
    public static bool TryParseCapturedId(object? rawResult, [NotNullWhen(true)] out string? draftId)
    {
        draftId = null;
        var text = rawResult switch
        {
            string s => s,
            TextContent tc => tc.Text,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            _ => null,
        };

        return text is not null
            && (TryParse(text, ToolDraftSession.EnglishCapture, out draftId) || TryParse(text, ToolDraftSession.PolishCapture, out draftId));
    }

    private static bool TryParse(string text, (string Prefix, string Suffix) capture, [NotNullWhen(true)] out string? draftId)
    {
        draftId = null;
        if (text.Length != capture.Prefix.Length + 64 + capture.Suffix.Length
            || !text.StartsWith(capture.Prefix, StringComparison.Ordinal)
            || !text.EndsWith(capture.Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var idSpan = text.AsSpan(capture.Prefix.Length, 64);
        foreach (var ch in idSpan)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        draftId = idSpan.ToString();
        return true;
    }
}

/// <summary>Server-side rules of a single draft turn. The resource must match the resource captured in the callbacks.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraftOptions
{
    public required ToolDraftResource Resource { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required Func<ToolDraftAuthorization, CancellationToken, ValueTask> AuthorizeAsync { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// The application reads its own store by the full identity; an ID from the endpoint is not authorization. A store that only loads leaves a
/// short gap: a draft rejected or replaced between the last check in <see cref="Toolbox.ExecuteDraftAsync"/> and the write is still executed.
/// A store in which drafts can be rejected or replaced should implement <see cref="IStartableToolDraftStore"/>, which closes the gap.
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public interface IToolDraftStore
{
    Task<ToolDraft?> LoadAsync(string tenant, string actor, ToolDraftResource resource, string id, CancellationToken ct = default);
}

/// <summary>Kind of server operation checked in <see cref="ToolDraftAuthorization"/>.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public enum ToolDraftOperation
{
    /// <summary>Preparing a draft in a chat turn (<c>Suggest</c>).</summary>
    Prepare,

    /// <summary>Executing an approved draft (<see cref="Toolbox.ExecuteDraftAsync"/> or <c>AutoExecute</c>).</summary>
    Execute,

    /// <summary>Undoing a previously executed draft (<see cref="Toolbox.UndoDraftAsync"/>).</summary>
    Undo,

    /// <summary>Explicit rejection of a pending draft by the user in the application interface.</summary>
    Reject,
}

/// <summary>Data for fresh server authorization before every Claim, undo and rejection, also before replaying a success.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraftAuthorization(ToolContext Caller, ToolDraftResource Resource, string DraftId, string Tool, string Version)
{
    public ToolDraftOperation Operation { get; init; } = ToolDraftOperation.Execute;
}

/// <summary>An additional read-only tool (e.g. a <c>show_*</c> widget from <c>UiCatalog</c> or screen navigation) included in a draft session.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public readonly record struct ToolDraftExtraTool(AIFunction Function, bool Trusted = false);

/// <summary>
/// Controlled refusal reasons, without the content of arguments and results. <see cref="Changed"/>: the store holds another version than the one the
/// user approved, so show the current one.
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public enum ToolDraftFailure { Invalid, NotFound, WrongContext, WrongTool, Expired, Held, NotComplete, AlreadyUsed, Unsupported, Changed }

[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed class ToolDraftException(ToolDraftFailure reason) : Exception($"The tool draft is not available for execution ({reason}).")
{
    public ToolDraftFailure Reason { get; } = reason;
}

/// <summary>
/// Extension of <see cref="IToolDraftStore"/> with a durable rejection of a draft in the store, which prevents a later
/// execution of the rejected draft by <see cref="Toolbox.ExecuteDraftAsync"/> from another circuit or endpoint.
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public interface IRejectableToolDraftStore : IToolDraftStore
{
    ValueTask<bool> RejectAsync(
        string tenant,
        string actor,
        ToolDraftResource resource,
        string id,
        CancellationToken ct = default);

    /// <summary>
    /// Rejects a draft only when the store still holds the version with the hash <paramref name="approvalHash"/>
    /// (<see cref="ToolDraft.ApprovalHash"/> of the version shown to the user). <c>false</c> means that nothing was rejected: the draft is missing or
    /// already rejected, its execution has started, or another proposal is stored under this identifier and still waits for a decision.
    /// <para>
    /// The comparison and the rejection are meant to be one atomic step (in a database: one conditional UPDATE by the hash saved with the draft).
    /// The default implementation takes two steps: it loads the draft, compares the hash and calls the rejection without a version. That protects a
    /// version saved before the load, but not one that reaches the store between the load and the rejection. A store in which a draft can be replaced
    /// from another session should have its own implementation.
    /// </para>
    /// </summary>
    async ValueTask<bool> RejectAsync(
        string tenant,
        string actor,
        ToolDraftResource resource,
        string id,
        string approvalHash,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approvalHash);
        var current = await LoadAsync(tenant, actor, resource, id, ct).ConfigureAwait(false);
        return current is not null
            && current.ApprovalHash == approvalHash
            && await RejectAsync(tenant, actor, resource, id, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Extension of <see cref="IToolDraftStore"/> that closes the race between executing a draft and a decision made at the same time in another
/// session. From <see cref="TryStartExecutionAsync"/> on, the store must refuse to reject or replace the draft, and must keep it as long as
/// its write can be undone or recovered.
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public interface IStartableToolDraftStore : IToolDraftStore
{
    /// <summary>
    /// Starts the execution of exactly this draft, in one atomic step (in a database: one conditional update). Returns <c>false</c> when the
    /// stored draft is missing, rejected or differs from <paramref name="draft"/> in anything, also in <see cref="ToolDraft.Guard"/> or
    /// <see cref="ToolDraft.ExpiresAt"/>. The same draft may be started again: the execution journal then replays the result or recovers an
    /// uncertain call. Count the starts, because each <see cref="ReleaseExecutionAsync"/> takes back only one.
    /// </summary>
    ValueTask<bool> TryStartExecutionAsync(ToolDraft draft, CancellationToken ct = default);

    /// <summary>
    /// Takes back one start whose write certainly did not run, for example because the execution journal could not be reached or another start is
    /// still executing the draft. When no start is left, the draft can be rejected or replaced again. It is not called after an uncertain result.
    /// </summary>
    ValueTask ReleaseExecutionAsync(ToolDraft draft, CancellationToken ct = default);

    /// <summary>
    /// One start has ended with a write or with an uncertain result. The draft stays started; the time for which it is kept for an undo or a recovery
    /// counts from here, because a write can run for a long time. Every start ends with this call or with <see cref="ReleaseExecutionAsync"/>, unless the
    /// process stops first. By default it does nothing, which is enough for a store that keeps started drafts without a time limit.
    /// </summary>
    ValueTask FinishExecutionAsync(ToolDraft draft, CancellationToken ct = default) => default;
}

/// <summary>Draft store entry with its state: the draft, an explicit rejection and the time it was marked as executed.</summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed record ToolDraftStoreEntry(ToolDraft Draft, bool Rejected, DateTimeOffset? ExecutedAt)
{
    /// <summary>Time of the last start of the execution; from then on the draft cannot be rejected. Null when none was started or the store does not record it.</summary>
    public DateTimeOffset? StartedAt { get; init; }
}

/// <summary>
/// Extension of <see cref="IToolDraftStore"/> with a list of the drafts of one user and resource. Lets the application rebuild draft
/// cards after a Blazor circuit is restored or after a restart: the draft store and
/// the execution journal are the source of truth, not circuit memory. The result also contains rejected drafts (with <see cref="ToolDraftStoreEntry.Rejected"/>).
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public interface IListableToolDraftStore : IToolDraftStore
{
    Task<IReadOnlyList<ToolDraftStoreEntry>> ListAsync(
        string tenant,
        string actor,
        ToolDraftResource resource,
        CancellationToken ct = default);
}

/// <summary>
/// In-memory store of sealed drafts (<see cref="IRejectableToolDraftStore"/>, <see cref="IStartableToolDraftStore"/>, <see cref="IListableToolDraftStore"/>),
/// isolated by the full tuple <c>(Tenant, Actor, Resource.Kind, Resource.Id, Id)</c>, for a single application node,
/// Blazor Server and tests. It does not persist drafts across process restarts or replicas. For draft cards to survive
/// circuit restoration, register one instance as a singleton and pass it to the component that rebuilds the cards.
/// <para>
/// Cleanup runs by itself, lazily during operations (at most once per <see cref="PurgeInterval"/>), or through
/// <see cref="PurgeExpired(DateTimeOffset)"/>. It removes only what can no longer be used: a draft that was not executed (pending or
/// rejected) after <see cref="ToolDraft.ExpiresAt"/>, and an executed one (<see cref="MarkExecuted"/>) only after the period in which the
/// write may be undone: <see cref="UndoWindow"/>, by default the result retention of the draft's journal (<see cref="ToolDraft.ResultRetention"/>),
/// after which compensation has no result to undo anyway. A draft started by <see cref="Toolbox.ExecuteDraftAsync"/> stays as long as the
/// execution runs, then for the same period from its end, and at least until <see cref="ToolDraft.ExpiresAt"/>. Save the drafts of writes executed in <c>AutoExecute</c> mode
/// with <see cref="SaveExecuted"/>; otherwise they disappear after <see cref="ToolDraft.ExpiresAt"/> and cannot be undone.
/// </para>
/// </summary>
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed class InMemoryToolDraftStore : IRejectableToolDraftStore, IStartableToolDraftStore, IListableToolDraftStore
{
    private readonly object _sync = new();
    private readonly Dictionary<DraftKey, StoredDraft> _drafts = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan? _undoWindow;
    private readonly TimeSpan _purgeInterval = TimeSpan.FromMinutes(1);
    private DateTimeOffset _nextPurge;

    public InMemoryToolDraftStore()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Store with its own clock (tests, <c>FakeTimeProvider</c>) for lazy cleanup.</summary>
    public InMemoryToolDraftStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _nextPurge = timeProvider.GetUtcNow() + _purgeInterval;
    }

    /// <summary>
    /// Period after being marked as executed during which a draft stays in the store so that it can be undone. <c>null</c> means the result
    /// retention of the journal of the given draft (<see cref="ToolDraft.ResultRetention"/>).
    /// </summary>
    public TimeSpan? UndoWindow
    {
        get => _undoWindow;
        init => _undoWindow = value is null || value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(UndoWindow), value, "The undo window must be positive.");
    }

    /// <summary>Minimum interval between lazy cleanups during store operations (1 minute by default).</summary>
    public TimeSpan PurgeInterval
    {
        get => _purgeInterval;
        init
        {
            _purgeInterval = value > TimeSpan.Zero
                ? value
                : throw new ArgumentOutOfRangeException(nameof(PurgeInterval), value, "The cleanup interval must be positive.");
            _nextPurge = _timeProvider.GetUtcNow() + value;
        }
    }

    /// <summary>Number of entries in the store (including rejected and executed ones), for tests and metrics.</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _drafts.Count;
            }
        }
    }

    /// <summary>
    /// Saves a sealed draft after checking structural integrity, identity consistency and the argument hash. A newer proposal of the same write
    /// takes the place of the stored one. Refuses (<c>false</c>) when the stored version was rejected, is held or its execution has started.
    /// </summary>
    public bool Save(ToolDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        _ = ToolDraftValues.Arguments(draft);
        var key = KeyOf(draft);
        lock (_sync)
        {
            PurgeIfDueLocked();
            if (_drafts.TryGetValue(key, out var existing))
            {
                if (!ToolDraftValues.SameWrite(existing.Draft, draft))
                {
                    throw new ToolDraftException(ToolDraftFailure.Invalid);
                }

                if (existing.Rejected || (existing.ExecutedAt ?? existing.StartedAt) is not null || existing.Draft.Guard.Held || draft.Guard.Held)
                {
                    return false;
                }

                if (ToolDraftValues.MoreRecent(draft, existing.Draft))
                {
                    _drafts[key] = existing with { Draft = draft };
                }

                return true;
            }

            _drafts[key] = new StoredDraft(draft, Rejected: false, ExecutedAt: null);
            return true;
        }
    }

    /// <summary>
    /// Replaces an earlier version of a draft with the same identifier by a new one (different arguments from a repeated model proposal).
    /// The new version is a new user decision, so it also replaces a rejected version. Refuses (<c>false</c>) when the previous
    /// version was marked as executed or its execution has started: such a write is not replaced under the same identifier, because
    /// undoing it must concern what was actually executed.
    /// </summary>
    public bool Replace(ToolDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        _ = ToolDraftValues.Arguments(draft);
        var key = KeyOf(draft);
        lock (_sync)
        {
            PurgeIfDueLocked();
            if (_drafts.TryGetValue(key, out var existing) && (existing.ExecutedAt ?? existing.StartedAt) is not null)
            {
                return false;
            }

            _drafts[key] = new StoredDraft(draft, Rejected: false, ExecutedAt: null);
            return true;
        }
    }

    /// <summary>
    /// Saves the draft of a write that has already run, also an uncertain one (<see cref="ToolDraftSession.GetAutoExecuted"/>), and marks it as
    /// executed. It takes the place of whatever was stored under this identifier, also of a rejected draft, because undoing must concern the write
    /// that ran. An execution of the same write that is still running stays counted.
    /// </summary>
    public void SaveExecuted(ToolDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        _ = ToolDraftValues.Arguments(draft);
        var key = KeyOf(draft);
        lock (_sync)
        {
            PurgeIfDueLocked();
            var now = _timeProvider.GetUtcNow();
            _drafts[key] = _drafts.TryGetValue(key, out var existing) && ToolDraftValues.SameWrite(existing.Draft, draft)
                // A running execution ends with the draft it has started with.
                ? existing with { Draft = existing.Running > 0 ? existing.Draft : draft, Rejected = false, ExecutedAt = existing.ExecutedAt ?? now }
                : new StoredDraft(draft, Rejected: false, ExecutedAt: now);
        }
    }

    /// <summary>
    /// Marks a draft as executed (also when uncertain): it stays in the store for <see cref="UndoWindow"/> from that moment, so that it can
    /// be undone. Call it after an approval; after a write in <c>AutoExecute</c> mode use <see cref="SaveExecuted"/>.
    /// </summary>
    public bool MarkExecuted(string tenant, string actor, ToolDraftResource resource, string id)
    {
        var key = CheckedKey(tenant, actor, resource, id);
        lock (_sync)
        {
            if (!_drafts.TryGetValue(key, out var existing))
            {
                return false;
            }

            if (existing.ExecutedAt is null)
            {
                _drafts[key] = existing with { ExecutedAt = _timeProvider.GetUtcNow() };
            }

            return true;
        }
    }

    /// <summary>Removes entries that can no longer be used (rules in the class description); returns the number removed.</summary>
    public int PurgeExpired(DateTimeOffset now)
    {
        lock (_sync)
        {
            return PurgeLocked(now);
        }
    }

    /// <summary>Saves a list of sealed drafts from <see cref="ToolDraftSession.Seal"/>.</summary>
    public int SaveRange(IEnumerable<ToolDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        var saved = 0;
        foreach (var draft in drafts)
        {
            if (Save(draft))
            {
                saved++;
            }
        }

        return saved;
    }

    /// <summary>
    /// Marks a draft as explicitly rejected by the user, so that a later <see cref="LoadAsync"/> returns <c>null</c>
    /// and the rejected draft cannot be executed by <see cref="Toolbox.ExecuteDraftAsync"/>. Returns <c>false</c> when the draft is missing
    /// or already rejected, and when its execution has started: the write may already be running.
    /// </summary>
    public bool TryReject(string tenant, string actor, ToolDraftResource resource, string id) =>
        TryRejectCore(tenant, actor, resource, id, approvalHash: null);

    private bool TryRejectCore(string tenant, string actor, ToolDraftResource resource, string id, string? approvalHash)
    {
        var key = CheckedKey(tenant, actor, resource, id);
        lock (_sync)
        {
            PurgeIfDueLocked();
            if (!_drafts.TryGetValue(key, out var existing) || existing.Rejected || (existing.ExecutedAt ?? existing.StartedAt) is not null
                || (approvalHash is not null && existing.Draft.ApprovalHash != approvalHash))
            {
                return false;
            }

            _drafts[key] = existing with { Rejected = true };
            return true;
        }
    }

    public ValueTask<bool> RejectAsync(
        string tenant,
        string actor,
        ToolDraftResource resource,
        string id,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(TryReject(tenant, actor, resource, id));
    }

    /// <inheritdoc/>
    public ValueTask<bool> RejectAsync(
        string tenant,
        string actor,
        ToolDraftResource resource,
        string id,
        string approvalHash,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approvalHash);
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(TryRejectCore(tenant, actor, resource, id, approvalHash));
    }

    /// <inheritdoc/>
    public ValueTask<bool> TryStartExecutionAsync(ToolDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ct.ThrowIfCancellationRequested();
        var key = KeyOf(draft);
        lock (_sync)
        {
            PurgeIfDueLocked();
            if (!_drafts.TryGetValue(key, out var existing) || existing.Rejected || existing.Draft != draft)
            {
                return ValueTask.FromResult(false);
            }

            _drafts[key] = existing with { Starts = existing.Starts + 1, Running = existing.Running + 1, StartedAt = _timeProvider.GetUtcNow() };
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public ValueTask ReleaseExecutionAsync(ToolDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ct.ThrowIfCancellationRequested();
        var key = KeyOf(draft);
        lock (_sync)
        {
            // Another version under the same identifier has its own starts.
            if (_drafts.TryGetValue(key, out var existing) && existing.Running > 0 && existing.Draft == draft)
            {
                _drafts[key] = existing with
                {
                    Starts = existing.Starts - 1,
                    Running = existing.Running - 1,
                    StartedAt = existing.Starts == 1 ? null : existing.StartedAt,
                };
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask FinishExecutionAsync(ToolDraft draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ct.ThrowIfCancellationRequested();
        var key = KeyOf(draft);
        lock (_sync)
        {
            if (_drafts.TryGetValue(key, out var existing) && existing.Running > 0 && existing.Draft == draft)
            {
                _drafts[key] = existing with { Running = existing.Running - 1, EndedAt = _timeProvider.GetUtcNow() };
            }
        }

        return ValueTask.CompletedTask;
    }

    public Task<ToolDraft?> LoadAsync(string tenant, string actor, ToolDraftResource resource, string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = CheckedKey(tenant, actor, resource, id);
        lock (_sync)
        {
            PurgeIfDueLocked();
            return Task.FromResult(_drafts.TryGetValue(key, out var existing) && !existing.Rejected ? existing.Draft : null);
        }
    }

    public Task<IReadOnlyList<ToolDraftStoreEntry>> ListAsync(
        string tenant,
        string actor,
        ToolDraftResource resource,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        ExecutionValues.Metadata(actor, nameof(actor), 200);
        ToolDraftValues.Resource(resource);
        lock (_sync)
        {
            PurgeIfDueLocked();
            var list = new List<ToolDraftStoreEntry>();
            foreach (var (key, stored) in _drafts)
            {
                if (key.Tenant == tenant && key.Actor == actor && key.ResourceKind == resource.Kind && key.ResourceId == resource.Id)
                {
                    list.Add(new ToolDraftStoreEntry(stored.Draft, stored.Rejected, stored.ExecutedAt) { StartedAt = stored.StartedAt });
                }
            }

            list.Sort(static (a, b) => a.Draft.CreatedAt.CompareTo(b.Draft.CreatedAt));
            return Task.FromResult<IReadOnlyList<ToolDraftStoreEntry>>(list);
        }
    }

    private void PurgeIfDueLocked()
    {
        var now = _timeProvider.GetUtcNow();
        if (now >= _nextPurge)
        {
            PurgeLocked(now);
        }
    }

    private int PurgeLocked(DateTimeOffset now)
    {
        _nextPurge = now + PurgeInterval;
        List<DraftKey>? toRemove = null;
        foreach (var (key, stored) in _drafts)
        {
            // A null time compares as false, so an executed draft follows only the undo window, a pending one only its expiry and a finished one both.
            var window = UndoWindow ?? stored.Draft.ResultRetention;
            if (stored.Running == 0 && !(now < stored.ExecutedAt + window) && !(now < stored.EndedAt + window)
                && (stored.ExecutedAt is not null || now >= stored.Draft.ExpiresAt))
            {
                (toRemove ??= []).Add(key);
            }
        }

        if (toRemove is null)
        {
            return 0;
        }

        foreach (var key in toRemove)
        {
            _drafts.Remove(key);
        }

        return toRemove.Count;
    }

    private static DraftKey KeyOf(ToolDraft draft) =>
        new(draft.Tenant, draft.Actor, draft.Resource.Kind, draft.Resource.Id, draft.Id);

    private static DraftKey CheckedKey(string tenant, string actor, ToolDraftResource resource, string id)
    {
        ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        ExecutionValues.Metadata(actor, nameof(actor), 200);
        ToolDraftValues.Resource(resource);
        ExecutionValues.Metadata(id, nameof(id), 128);
        return new DraftKey(tenant, actor, resource.Kind, resource.Id, id);
    }

    private readonly record struct DraftKey(string Tenant, string Actor, string ResourceKind, string ResourceId, string Id);

    /// <summary>Starts are those that were not taken back; Running are those of them that have not ended yet.</summary>
    private readonly record struct StoredDraft(ToolDraft Draft, bool Rejected, DateTimeOffset? ExecutedAt,
        int Starts = 0, int Running = 0, DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null);
}

/// <summary>Reflection-free serialization of drafts, also in a Native AOT application.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ToolDraft))]
[JsonSerializable(typeof(ToolDraft[]))]
[Experimental(ZiarnoDiagnostics.ToolDrafts)]
public sealed partial class ToolDraftJsonContext : JsonSerializerContext;

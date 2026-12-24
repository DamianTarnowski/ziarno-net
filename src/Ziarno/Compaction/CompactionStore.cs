namespace Ziarno.Compaction;

/// <summary>
/// Summary of the beginning of a conversation, stored under a key (a hash of the summary task, payer, instructions and summarized messages).
/// </summary>
/// <param name="Text">Summary text (without Ziarno's markers).</param>
/// <param name="Task">Task of the conversation whose beginning it summarizes.</param>
/// <param name="Tenant">Tenant of the call's payer (null: no payer); used to delete a tenant's data.</param>
/// <param name="SummarizedMessages">How many conversation messages (after the instructions at the top) it covers.</param>
/// <param name="SummarizedTokens">Token estimate of the summarized part.</param>
/// <param name="Model">Alias of the model that wrote the summary (null: unknown).</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="User">User of the payer (null: no user); used to delete data when an account is removed (GDPR).</param>
public sealed record CompactionSummary(
    string Text, string Task, string? Tenant, int SummarizedMessages, long SummarizedTokens, string? Model, DateTimeOffset CreatedAt,
    string? User = null);

/// <summary>
/// Store of compaction summaries. The key is a content hash, so every application instance that gets the same history looks for the same
/// key. <see cref="AddAsync"/> means "the first write wins": when the key already exists, it returns the summary saved earlier and does
/// not overwrite it. Two instances that computed a summary at the same time therefore keep using the same text (a different text would
/// change the beginning of the request and break the prompt cache). The default is in process memory
/// (<see cref="InMemoryCompactionStore"/>); several instances need a shared store, for example one backed by a database.
/// </summary>
public interface ICompactionStore
{
    /// <summary>The summary under the key, or null.</summary>
    ValueTask<CompactionSummary?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Saves if the key does not exist yet; returns the summary that is in the store after the write (the first write wins).</summary>
    ValueTask<CompactionSummary> AddAsync(string key, CompactionSummary summary, CancellationToken cancellationToken);

    /// <summary>
    /// A write covered by the activity registry. Calls <paramref name="markUnconfirmed"/> when, after an error, the durable outcome of the
    /// write remains unknown. By default, an error from a store that does not distinguish write outcomes leaves the write for reconciliation.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Activities)]
    async ValueTask<CompactionSummary> AddTrackedAsync(string key, CompactionSummary summary, Action markUnconfirmed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(markUnconfirmed);
        cancellationToken.ThrowIfCancellationRequested();
        try { return await AddAsync(key, summary, cancellationToken).ConfigureAwait(false); }
        catch (Exception)
        {
            markUnconfirmed();
            throw;
        }
    }
}

/// <summary>
/// Summary store in process memory with a limit on the number of entries (the least recently used are evicted). Sufficient for a single
/// instance; after a restart the summaries are computed again (a one-time cost and one cache miss per conversation).
/// </summary>
public sealed class InMemoryCompactionStore : ICompactionStore
{
    private readonly int _maxEntries;
    private readonly Dictionary<string, LinkedListNode<(string Key, CompactionSummary Summary)>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, CompactionSummary Summary)> _order = new();
    private readonly Lock _lock = new();

    /// <param name="maxEntries">Maximum number of summaries in memory (10,000 by default; at about 3 KB per summary, about 30 MB).</param>
    public InMemoryCompactionStore(int maxEntries = 10_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
    }

    /// <summary>Number of summaries in memory.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    public ValueTask<CompactionSummary?> GetAsync(string key, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                return ValueTask.FromResult<CompactionSummary?>(null);
            }

            _order.Remove(node);
            _order.AddFirst(node);
            return ValueTask.FromResult<CompactionSummary?>(node.Value.Summary);
        }
    }

    public ValueTask<CompactionSummary> AddAsync(string key, CompactionSummary summary, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(summary);
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _order.Remove(existing);
                _order.AddFirst(existing);
                return ValueTask.FromResult(existing.Value.Summary);
            }

            _entries[key] = _order.AddFirst((key, summary));
            while (_entries.Count > _maxEntries && _order.Last is { } last)
            {
                _order.RemoveLast();
                _entries.Remove(last.Value.Key);
            }

            return ValueTask.FromResult(summary);
        }
    }

    ValueTask<CompactionSummary> ICompactionStore.AddTrackedAsync(string key, CompactionSummary summary, Action markUnconfirmed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(markUnconfirmed);
        cancellationToken.ThrowIfCancellationRequested();
        return AddAsync(key, summary, cancellationToken);
    }

    /// <summary>
    /// Deletes summaries of the user's conversations (GDPR account deletion); <paramref name="tenant"/> null means in all tenants.
    /// Returns the number of deleted summaries.
    /// </summary>
    public int DeleteUser(string? tenant, string userId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        return Delete(s => s.User == userId && (tenant is null || s.Tenant == tenant));
    }

    /// <summary>Deletes summaries of the tenant's conversations (when a tenant leaves). Returns the number of deleted summaries.</summary>
    public int DeleteTenant(string tenant)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenant);
        return Delete(s => s.Tenant == tenant);
    }

    private int Delete(Func<CompactionSummary, bool> match)
    {
        lock (_lock)
        {
            var removed = 0;
            for (var node = _order.First; node is not null;)
            {
                var next = node.Next;
                if (match(node.Value.Summary))
                {
                    _order.Remove(node);
                    _entries.Remove(node.Value.Key);
                    removed++;
                }

                node = next;
            }

            return removed;
        }
    }
}

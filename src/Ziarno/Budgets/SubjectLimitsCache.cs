using System.Collections.Concurrent;

namespace Ziarno.Budgets;

/// <summary>
/// Cache for the asynchronous payer limits delegate: <c>(tenant, user) → limits</c> from the application's table is called on every
/// reservation (every model call, tool round, embedding, decision, reranking), so without a cache it means one query to the application
/// database per call. The key is the (tenant, user) pair: the same person in two tenants has two separate entries, so the limit of one
/// tenant never reaches the other. A null result (default limits) is cached too; an exception from the delegate is not cached and
/// propagates to the caller (no reservation is made). This file may also be compiled into other packages (an internal class, without
/// InternalsVisibleTo between packages, like <c>ZiarnoDiagnostics</c>).
/// </summary>
internal sealed class SubjectLimitsCache(
    Func<BudgetSubject, CancellationToken, ValueTask<BudgetLimits?>> source, TimeSpan duration, TimeProvider time)
{
    /// <summary>Upper bound on entries; once it is exceeded, the cache starts from scratch (memory does not grow with many users).</summary>
    internal const int MaxEntries = 10_000;

    /// <summary>From this many entries, a write also removes expired entries (user identifiers do not stay in memory forever).</summary>
    private const int SweepAbove = 512;

    private readonly ConcurrentDictionary<(string Tenant, string User), (BudgetLimits? Limits, long ExpiresTicks)> _entries = new();
    private readonly Lock _gate = new();

    // Cache generation: every invalidation increments it, and a delegate read started before the invalidation no longer stores its
    // (possibly stale) result, so a blocked limit does not come back from a slow query for another 30 s.
    private long _generation;

    /// <summary>Payer limits: from the cache when the entry is fresh, otherwise from the application's delegate.</summary>
    public async ValueTask<BudgetLimits?> GetAsync(BudgetSubject subject, CancellationToken cancellationToken)
    {
        if (duration <= TimeSpan.Zero)
        {
            return await source(subject, cancellationToken).ConfigureAwait(false);
        }

        // Tenant and user are separate in the key (as in the counters): concatenated text "a/b" + "c" would collide with "a" + "b/c".
        var key = (subject.Tenant, subject.User ?? "");
        var now = time.GetUtcNow().UtcTicks;
        if (_entries.TryGetValue(key, out var cached) && cached.ExpiresTicks > now)
        {
            return cached.Limits;
        }

        var generation = Interlocked.Read(ref _generation);
        var limits = await source(subject, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (_generation == generation)
            {
                var at = time.GetUtcNow().UtcTicks;
                if (_entries.Count >= MaxEntries)
                {
                    _entries.Clear();
                }
                else if (_entries.Count >= SweepAbove)
                {
                    foreach (var entry in _entries.Where(e => e.Value.ExpiresTicks <= at).ToList())
                    {
                        _entries.TryRemove(entry.Key, out _);
                    }
                }

                // Saturate instead of overflowing: TimeSpan.MaxValue means "until invalidated", not an exception on every reservation.
                var expires = duration.Ticks >= DateTimeOffset.MaxValue.UtcTicks - at ? long.MaxValue : at + duration.Ticks;
                _entries[key] = (limits, expires);
            }
        }

        return limits;
    }

    /// <summary>
    /// Forgets limits: all of them (null), of a whole tenant (a payer without a user; this includes its users' entries, because they carry
    /// the tenant limits) or of a single (tenant, user) pair.
    /// </summary>
    public void Invalidate(BudgetSubject? subject)
    {
        lock (_gate)
        {
            _generation++;
            if (subject is null)
            {
                _entries.Clear();
            }
            else if (subject.User is null)
            {
                Remove(k => BudgetTier.BelongsTo(k.Tenant, subject.Tenant));
            }
            else
            {
                _entries.TryRemove((subject.Tenant, subject.User), out _);
            }
        }
    }

    /// <summary>User anonymization: removes the user's entries in one tenant or in all tenants (<paramref name="tenant"/> null).</summary>
    public void InvalidateUser(string? tenant, string user)
    {
        lock (_gate)
        {
            _generation++;
            Remove(k => k.User == user && (tenant is null || BudgetTier.BelongsTo(k.Tenant, tenant)));
        }
    }

    private void Remove(Func<(string Tenant, string User), bool> match)
    {
        foreach (var key in _entries.Keys.Where(match).ToList())
        {
            _entries.TryRemove(key, out _);
        }
    }
}

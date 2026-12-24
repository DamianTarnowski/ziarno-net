using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Video;

/// <summary>
/// In-process memory of completed video operations: collecting the same handle again does not download the clip a second time. Bounded by
/// the total size of clips, the number of entries and time; when space runs out, the oldest entries are dropped. A result larger than the
/// whole limit is not stored (collecting it downloads it from the provider again, without a second settlement, which is guarded by
/// <see cref="RecentIds"/> and the settlement marker in the budget).
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
internal sealed class VideoResultCache(long maxBytes, TimeSpan timeToLive, TimeProvider time)
{
    private const int MaxEntries = 4_096;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _order = new();
    private long _bytes;

    /// <summary>Total size of the clips in memory (bytes).</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
            {
                return _bytes;
            }
        }
    }

    /// <summary>Number of remembered operations.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _map.Count;
            }
        }
    }

    public bool TryGet(string operationId, [NotNullWhen(true)] out VideoOperation? operation)
    {
        lock (_lock)
        {
            EvictExpired(time.GetUtcNow().ToUnixTimeMilliseconds());
            if (_map.TryGetValue(operationId, out var node))
            {
                operation = node.Value.Operation;
                return true;
            }
        }

        operation = null;
        return false;
    }

    public void Add(string operationId, VideoOperation operation)
    {
        if (timeToLive <= TimeSpan.Zero)
        {
            return;
        }

        var bytes = operation.Result?.Videos.Sum(static v => (long)v.Data.Length) ?? 0L;
        if (bytes > maxBytes)
        {
            return;
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            if (_map.Remove(operationId, out var existing))
            {
                _order.Remove(existing);
                _bytes -= existing.Value.Bytes;
            }

            EvictExpired(now);
            while (_order.First is { } oldest && (_bytes + bytes > maxBytes || _map.Count >= MaxEntries))
            {
                RemoveNode(oldest);
            }

            _map[operationId] = _order.AddLast(new Entry(operationId, operation, bytes, now + (long)timeToLive.TotalMilliseconds));
            _bytes += bytes;
        }
    }

    // Constant time to live: expiry order equals insertion order, so removing from the front of the list is enough.
    private void EvictExpired(long nowUnixMs)
    {
        while (_order.First is { } oldest && oldest.Value.ExpiresUnixMs <= nowUnixMs)
        {
            RemoveNode(oldest);
        }
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        _order.Remove(node);
        _map.Remove(node.Value.Id);
        _bytes -= node.Value.Bytes;
    }

    private sealed record Entry(string Id, VideoOperation Operation, long Bytes, long ExpiresUnixMs);
}

/// <summary>
/// Identifiers of video operations settled in this process (the process-level "exactly once" gate), bounded by number
/// and time, with the oldest dropped first. Between processes the gate is the settlement marker of a durable budget store.
/// </summary>
internal sealed class RecentIds(int capacity, TimeSpan timeToLive, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _set = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, long ExpiresUnixMs)> _order = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _set.Count;
            }
        }
    }

    public bool Contains(string id)
    {
        lock (_lock)
        {
            Evict(time.GetUtcNow().ToUnixTimeMilliseconds());
            return _set.Contains(id);
        }
    }

    public void Add(string id)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            Evict(now);
            if (!_set.Add(id))
            {
                return;
            }

            _order.Enqueue((id, now + (long)timeToLive.TotalMilliseconds));
            while (_order.Count > capacity)
            {
                _set.Remove(_order.Dequeue().Id);
            }
        }
    }

    private void Evict(long nowUnixMs)
    {
        while (_order.TryPeek(out var oldest) && oldest.ExpiresUnixMs <= nowUnixMs)
        {
            _set.Remove(_order.Dequeue().Id);
        }
    }
}

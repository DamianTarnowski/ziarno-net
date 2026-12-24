namespace Ziarno.Pipeline;

/// <summary>
/// Clients created by the providers: one per contract, name and timeouts, created at most once and disposed together with the library's client.
/// A failed creation is not remembered, so the next call tries again.
/// </summary>
internal sealed class ProviderClientCache : IDisposable
{
    private readonly record struct Key(Type Contract, string Name, int? TimeoutSeconds, int? HeadersTimeoutSeconds);

    private readonly Lock _gate = new();
    private readonly Dictionary<Key, object> _clients = [];
    private bool _disposed;

    public T Get<T>(string name, Func<T> create) where T : class => Get(name, null, null, create);

    /// <param name="name">Provider name from the configuration (for embeddings, the name of the embedding); case does not matter.</param>
    /// <param name="timeoutSeconds">The task's own request timeout; null: the provider's setting.</param>
    /// <param name="headersTimeoutSeconds">The task's own headers timeout; null: the provider's setting.</param>
    /// <param name="create">Creates the client on first use, under the lock.</param>
    public T Get<T>(string name, int? timeoutSeconds, int? headersTimeoutSeconds, Func<T> create) where T : class
    {
        var key = new Key(typeof(T), name.ToUpperInvariant(), timeoutSeconds, headersTimeoutSeconds);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_clients.TryGetValue(key, out var client))
            {
                _clients[key] = client = create();
            }

            return (T)client;
        }
    }

    public void Dispose()
    {
        List<object> clients;
        lock (_gate)
        {
            _disposed = true;
            clients = [.. _clients.Values.Distinct(ReferenceEqualityComparer.Instance)];
            _clients.Clear();
        }

        foreach (var client in clients.OfType<IDisposable>())
        {
            client.Dispose();
        }
    }
}

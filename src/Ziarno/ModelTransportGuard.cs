using System.Globalization;

namespace Ziarno;

/// <summary>
/// Metadata of a single physical attempt to send an HTTP request to a model provider, without the request body, headers, query
/// parameters or credentials.
/// </summary>
/// <param name="Provider">Provider name from the Ziarno configuration.</param>
/// <param name="Model">Model ID at the provider (null when the layer did not give it).</param>
/// <param name="RequestUri">Target address without credentials, query parameters and fragment (scheme, host, port, path).</param>
public readonly record struct ModelTransportAttempt(string Provider, string? Model, Uri? RequestUri);

/// <summary>
/// Active scope of the guard on physical model transport attempts (<see cref="ModelTransportGuard"/>).
/// Closed with a <c>using</c> block like <see cref="UsageScope"/>; safe for parallel work within the scope.
/// </summary>
public sealed class ModelTransportScope : IDisposable
{
    private readonly ModelTransportScope? _parent;
    private readonly long? _maxAttempts;
    private readonly Func<ModelTransportAttempt, bool>? _predicate;
    private long _used;
    private long _blocked;
    private int _disposed;

    internal ModelTransportScope(ModelTransportScope? parent, long? maxAttempts, Func<ModelTransportAttempt, bool>? predicate)
    {
        _parent = parent;
        _maxAttempts = maxAttempts;
        _predicate = predicate;
    }

    internal ModelTransportScope? Parent => _parent;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal bool HasPredicate => _predicate is not null;

    /// <summary>Hard limit of attempts for this scope; null: the scope uses its own decision function.</summary>
    public long? MaxAttempts => _maxAttempts;

    /// <summary>Number of physical attempts allowed to be sent in this scope.</summary>
    public long UsedAttempts => Interlocked.Read(ref _used);

    /// <summary>Number of attempts this scope blocked before sending.</summary>
    public long BlockedAttempts => Interlocked.Read(ref _blocked);

    /// <summary>Attempts left within this scope's limit; null: the scope has no fixed numeric limit.</summary>
    public long? RemainingAttempts => _maxAttempts is { } max ? Math.Max(0, max - UsedAttempts) : null;

    internal bool EvaluatePredicate(ModelTransportAttempt attempt, out string? reason)
    {
        if (IsDisposed || _predicate is null)
        {
            reason = null;
            return true;
        }

        if (!_predicate(attempt))
        {
            Interlocked.Increment(ref _blocked);
            reason = "refused by the transport attempt guard";
            return false;
        }

        reason = null;
        return true;
    }

    internal bool TryReserveLimit(out string? reason, out bool reserved)
    {
        if (IsDisposed || _maxAttempts is not { } max)
        {
            reason = null;
            reserved = false;
            return true;
        }

        while (true)
        {
            var current = Interlocked.Read(ref _used);
            if (current >= max)
            {
                Interlocked.Increment(ref _blocked);
                reason = string.Create(CultureInfo.InvariantCulture, $"limit of {max} transport attempts exhausted");
                reserved = false;
                return false;
            }

            if (Interlocked.CompareExchange(ref _used, current + 1, current) == current)
            {
                reason = null;
                reserved = true;
                return true;
            }
        }
    }

    internal void CommitPredicateUse() => Interlocked.Increment(ref _used);

    internal void ReleaseReservation() => Interlocked.Decrement(ref _used);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ModelTransportGuard.Restore(this, _parent);
        }
    }
}

/// <summary>
/// Hard gate before an HTTP request is physically sent to a model provider (<c>ProviderHttp.SendAsync</c>).
/// It acts before <c>HttpClient.SendAsync</c> is called and before the attempt is counted in <c>ModelTransportAttempts</c>, so a blocked
/// attempt never reaches the network (its count of sent attempts is 0). It covers only HTTP calls that go through
/// <c>ProviderHttp.SendAsync</c> (it does not intercept OAuth/MSI token refreshes or WebSocket connections in <c>ProviderWebSockets</c>).
/// A refusal throws <see cref="LlmException"/> with the kind <see cref="LlmErrorKind.BudgetExceeded"/> and the code
/// <see cref="LlmException.TransportAttemptLimitCode"/>: no retries, no failover to a fallback model and no opening of the model's circuit
/// breaker. Nested scopes apply together (a refusal by any of them rolls back the reservation of the others).
/// </summary>
public static class ModelTransportGuard
{
    private static readonly AsyncLocal<ModelTransportScope?> CurrentScope = new();

    /// <summary>Active guard scope in the current asynchronous flow (null: no restriction).</summary>
    public static ModelTransportScope? Current => ActiveHead();

    /// <summary>
    /// Limits the number of physical HTTP transport attempts (<c>ProviderHttp.SendAsync</c>) in the current flow to at most
    /// <paramref name="maxAttempts"/> (0 blocks every attempt before sending). Safe with parallel requests and batches.
    /// </summary>
    public static ModelTransportScope Limit(long maxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxAttempts);
        var scope = new ModelTransportScope(ActiveHead(), maxAttempts, predicate: null);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>
    /// Runs your own synchronous condition before every HTTP transport attempt; returning <c>false</c> blocks the attempt before sending
    /// (<see cref="LlmErrorKind.BudgetExceeded"/> with the code <see cref="LlmException.TransportAttemptLimitCode"/>).
    /// </summary>
    public static ModelTransportScope Use(Func<ModelTransportAttempt, bool> allow)
    {
        ArgumentNullException.ThrowIfNull(allow);
        var scope = new ModelTransportScope(ActiveHead(), maxAttempts: null, allow);
        CurrentScope.Value = scope;
        return scope;
    }

    internal static void Restore(ModelTransportScope closing, ModelTransportScope? parent)
    {
        if (ReferenceEquals(CurrentScope.Value, closing))
        {
            while (parent is { IsDisposed: true })
            {
                parent = parent.Parent;
            }

            CurrentScope.Value = parent;
        }
    }

    private static ModelTransportScope? ActiveHead()
    {
        var head = CurrentScope.Value;
        while (head is { IsDisposed: true })
        {
            head = head.Parent;
        }

        return head;
    }

    internal static void CheckBeforeSend(string provider, string? model, Uri? requestUri)
    {
        var head = ActiveHead();
        if (head is null)
        {
            return;
        }

        var attempt = new ModelTransportAttempt(provider, model, SanitizeUri(requestUri));
        var active = new List<ModelTransportScope>();
        for (var scope = head; scope is not null; scope = scope.Parent)
        {
            if (!scope.IsDisposed)
            {
                active.Add(scope);
            }
        }

        if (active.Count == 0)
        {
            return;
        }

        // Step 1: predicate conditions first, so a rejection never temporarily takes slots in nested numeric limits.
        List<ModelTransportScope>? predicates = null;
        foreach (var scope in active)
        {
            if (!scope.HasPredicate)
            {
                continue;
            }

            if (!scope.EvaluatePredicate(attempt, out var reason))
            {
                throw Blocked(provider, model, reason!);
            }

            (predicates ??= []).Add(scope);
        }

        // Step 2: reserve the numeric limits (rolled back atomically when any of them is exceeded).
        List<ModelTransportScope>? reserved = null;
        try
        {
            foreach (var scope in active)
            {
                if (!scope.TryReserveLimit(out var reason, out var didReserve))
                {
                    Rollback(reserved);
                    throw Blocked(provider, model, reason!);
                }

                if (didReserve)
                {
                    (reserved ??= []).Add(scope);
                }
            }
        }
        catch (Exception) when (reserved is { Count: > 0 })
        {
            Rollback(reserved);
            throw;
        }

        // Step 3: only after all limits have passed is the use counted in the predicate scopes.
        if (predicates is not null)
        {
            foreach (var scope in predicates)
            {
                scope.CommitPredicateUse();
            }
        }
    }

    private static LlmException Blocked(string provider, string? model, string reason) => new(
        LlmErrorKind.BudgetExceeded,
        $"{provider}: transport attempt blocked before sending ({reason}) for model {model ?? "(none)"}.",
        provider,
        model,
        providerCode: LlmException.TransportAttemptLimitCode);

    private static void Rollback(List<ModelTransportScope>? reserved)
    {
        if (reserved is null)
        {
            return;
        }

        for (var i = reserved.Count - 1; i >= 0; i--)
        {
            reserved[i].ReleaseReservation();
        }

        reserved.Clear();
    }

    internal static Uri? SanitizeUri(Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        if (!uri.IsAbsoluteUri)
        {
            var raw = uri.OriginalString;
            var cut = raw.IndexOfAny(['?', '#']);
            return cut < 0 ? uri : new Uri(raw[..cut], UriKind.Relative);
        }

        if (string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment))
        {
            return uri;
        }

        return new UriBuilder(uri)
        {
            UserName = "",
            Password = "",
            Query = "",
            Fragment = "",
        }.Uri;
    }
}

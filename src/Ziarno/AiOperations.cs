namespace Ziarno;

/// <summary>
/// Identity of an application operation that links AI calls and the tool audit. It holds only identifiers, a name and an optional
/// version of the application logic: no prompts, user data or credentials. The same identifier can be carried explicitly
/// to a worker through <see cref="ZiarnoContext"/>. Correlation does not mean deduplication or durable execution of the operation.
/// </summary>
public sealed record AiOperationContext
{
    private readonly string? _parentId;
    private readonly string? _version;

    /// <summary>An operation with an identifier of up to 128 characters and a name of up to 200 characters; the values must not be empty or contain control characters.</summary>
    public AiOperationContext(string id, string name)
    {
        Id = Check(id, nameof(id), 128);
        Name = Check(name, nameof(name), 200);
    }

    /// <summary>Application identifier (up to 128 characters), compared exactly and case-sensitively.</summary>
    public string Id { get; }

    /// <summary>Name of the kind of operation (up to 200 characters), for example "read-invoice"; without document content or personal data.</summary>
    public string Name { get; }

    /// <summary>Identifier of the parent operation (up to 128 characters); null means a root operation. An operation cannot be its own parent.</summary>
    public string? ParentId
    {
        get => _parentId;
        init
        {
            if (value is not null)
            {
                Check(value, nameof(ParentId), 128);
                if (string.Equals(value, Id, StringComparison.Ordinal))
                {
                    throw new ArgumentException("An AI operation cannot be its own parent.", nameof(ParentId));
                }
            }

            _parentId = value;
        }
    }

    /// <summary>Optional version of the application's operation logic (up to 100 characters), for example "read-v2"; it is not the provider's model version.</summary>
    public string? Version
    {
        get => _version;
        init => _version = value is null ? null : Check(value, nameof(Version), 100);
    }

    internal void Validate()
    {
        Check(Id, nameof(Id), 128);
        Check(Name, nameof(Name), 200);
        if (ParentId is not null)
        {
            Check(ParentId, nameof(ParentId), 128);
            if (string.Equals(ParentId, Id, StringComparison.Ordinal))
            {
                throw new ArgumentException("An AI operation cannot be its own parent.", nameof(ParentId));
            }
        }

        if (Version is not null)
        {
            Check(Version, nameof(Version), 100);
        }
    }

    private static string Check(string value, string parameter, int maxLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        if (value.Length > maxLength || value.Any(char.IsControl))
        {
            throw new ArgumentException($"The value must have at most {maxLength} characters and must not contain control characters.", parameter);
        }

        return value;
    }
}

/// <summary>
/// Scope of an application operation in the current async flow. A nested <see cref="Begin(string, string?, string?)"/> creates
/// a new operation with the parent's identifier; <see cref="Begin(AiOperationContext)"/> restores exactly the given context.
/// Close the scope in the same flow, in the reverse order of opening (<c>using</c>).
/// </summary>
public sealed class AiOperationScope : IDisposable
{
    private sealed record Scope(AiOperationContext Operation, Budgets.BudgetSubject? Subject)
    {
        internal System.Collections.Concurrent.ConcurrentDictionary<string, string> LiteLlmRevisions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }
    private static readonly AsyncLocal<Scope?> CurrentContext = new();
    private readonly Scope? _previous;
    private int _disposed;

    private AiOperationScope(AiOperationContext? context)
    {
        context?.Validate();
        _previous = CurrentContext.Value;
        CurrentContext.Value = context is null ? null : new(context, Budgets.LlmBudget.Subject);
    }

    /// <summary>Operation of the current flow; null outside a scope.</summary>
    public static AiOperationContext? Current => CurrentContext.Value?.Operation;
    internal static Budgets.BudgetSubject? CurrentPayer => CurrentContext.Value?.Subject;
    internal static string? CurrentTenant => CurrentPayer?.Tenant;

    internal static bool PinLiteLlmRevision(string task, string revision) =>
        CurrentContext.Value?.LiteLlmRevisions.GetOrAdd(task, revision) is not { } expected
        || string.Equals(expected, revision, StringComparison.Ordinal);

    /// <summary>
    /// Starts an operation; without <paramref name="id"/> it creates a new GUID identifier. The current operation becomes its parent,
    /// and the version comes only from this call. This is a correlation identifier, not an idempotency key.
    /// </summary>
    public static AiOperationScope Begin(string name, string? id = null, string? version = null) =>
        new(new AiOperationContext(id ?? Guid.NewGuid().ToString("N"), name) { ParentId = Current?.Id, Version = version });

    /// <summary>Restores an operation without changing its identifier, parent or version; the current flow does not add a parent to it.</summary>
    public static AiOperationScope Begin(AiOperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new AiOperationScope(context);
    }

    /// <summary>Full worker context: null removes the operation of the earlier flow until the end of the scope.</summary>
    internal static AiOperationScope Restore(AiOperationContext? context) => new(context);

    /// <summary>Restores the previous operation; closing it again changes nothing.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            CurrentContext.Value = _previous;
        }
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Ziarno.Tools.Execution;

/// <summary>State of a specific application step. Uncertain states do not permit blindly repeating the write.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public enum ToolExecutionState { Running = 0, Succeeded = 1, Uncertain = 2, Undoing = 3, Undone = 4, UndoUncertain = 5 }

/// <summary>Action allowed after the journal's atomic decision.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public enum ToolExecutionAction { Execute, Replay, Recover, Undo, ReplayUndo, RecoverUndo, Blocked }

/// <summary>Explicit reason for stopping a step; messages contain neither the arguments nor the result of the tool.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public enum ToolExecutionErrorKind
{
    Conflict, InProgress, Uncertain, ResultUnavailable, LeaseLost, Undone, NotFound, WrongTool, ReadOnly,
    MissingContext, InvalidResult, RecoveryUnavailable, UndoUnavailable,
}

/// <summary>Failure code saved in the journal instead of a free-form exception message.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public enum ToolExecutionFailure
{
    Thrown = 0, Canceled = 1, OutputUnsupported = 2, RecoveryUnknown = 3, LeaseExpired = 4, PersistenceFailure = 5, PolicyChanged = 6,
    DisclosureBlocked = 7,
}

/// <summary>Kind of a persisted transition; the event stores no lease, arguments or result.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public enum ToolExecutionEventKind { Claimed = 0, Completed = 1, Uncertain = 2, Purged = 3 }

/// <summary>Durable audit of step state metadata, in the order assigned by the store.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolExecutionEvent(long Sequence, ToolExecutionState State, ToolExecutionEventKind Kind,
    ToolExecutionFailure? Failure, DateTimeOffset Timestamp);

/// <summary>
/// Identity of a server step. Arguments are only a hash; the raw content does not go into the journal.
/// AiOperation serves correlation and is not part of the comparison for a retry of the same step.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolExecutionRequest
{
    private readonly AiOperationContext? _aiOperation;
    public ToolExecutionRequest(string tenant, string executionId, string? user, string tool, string version,
        string argumentsHash, TimeSpan resultRetention)
    {
        Tenant = ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        ExecutionId = ExecutionValues.Metadata(executionId, nameof(executionId), 128);
        User = user is null ? null : ExecutionValues.Metadata(user, nameof(user), 200);
        Tool = ExecutionValues.Metadata(tool, nameof(tool), 64);
        Version = ExecutionValues.Metadata(version, nameof(version), 100);
        if (argumentsHash is null || argumentsHash.Length != 64 || argumentsHash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("The argument hash must be written as 64 lowercase hexadecimal digits.", nameof(argumentsHash));
        ExecutionValues.Retention(resultRetention);
        ArgumentsHash = argumentsHash;
        ResultRetention = resultRetention;
    }

    public string Tenant { get; }
    public string ExecutionId { get; }
    public string? User { get; }
    public string Tool { get; }
    public string Version { get; }
    public string ArgumentsHash { get; }
    public TimeSpan ResultRetention { get; }
    public AiOperationContext? AiOperation
    {
        get => _aiOperation;
        init
        {
            if (value is not null)
            {
                value.Validate();
                ExecutionValues.Metadata(value.Id, nameof(AiOperation), 128);
                ExecutionValues.Metadata(value.Name, nameof(AiOperation), 200);
                if (value.ParentId is not null) ExecutionValues.Metadata(value.ParentId, nameof(AiOperation), 128);
                if (value.Version is not null) ExecutionValues.Metadata(value.Version, nameof(AiOperation), 100);
            }
            _aiOperation = value;
        }
    }

    /// <summary>Exact comparison of the effect and the replay rules, without the correlation of a new HTTP request.</summary>
    public bool HasSameIdentity(ToolExecutionRequest other) =>
        Tenant == other.Tenant && ExecutionId == other.ExecutionId && User == other.User && Tool == other.Tool
        && Version == other.Version && ArgumentsHash == other.ArgumentsHash && ResultRetention == other.ResultRetention;
}

/// <summary>Persisted state; results may contain application data and require explicit retention and read authorization.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolExecutionSnapshot(
    ToolExecutionRequest Request, ToolExecutionState State,
    ToolStoredResult? ExecuteResult, ToolStoredResult? UndoResult, bool ResultsPurged,
    DateTimeOffset? ResultExpiresAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? LeaseExpiresAt)
{
    public string IdempotencyKey => ToolExecutionKeys.Execute(Request.Tenant, Request.ExecutionId);
    public string UndoIdempotencyKey => ToolExecutionKeys.Undo(Request.Tenant, Request.ExecutionId);
}

/// <summary>The owner token concerns only the granted lease; its former holder cannot change the new state.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolExecutionClaim(
    ToolExecutionSnapshot Snapshot, ToolExecutionAction Action, Guid? Fence = null, ToolExecutionErrorKind? BlockReason = null);

/// <summary>Step error with a code the application can handle, without data content in the message.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed class ToolExecutionException : Exception
{
    public ToolExecutionException(ToolExecutionErrorKind kind)
        : base(MessageFor(kind)) => Kind = kind;

    public ToolExecutionErrorKind Kind { get; }

    private static string MessageFor(ToolExecutionErrorKind kind) => kind switch
    {
        ToolExecutionErrorKind.Conflict => "This tool step already has a different execution identity.",
        ToolExecutionErrorKind.InProgress => "The tool step is already being executed.",
        ToolExecutionErrorKind.ResultUnavailable => "The step result is no longer available for replay.",
        ToolExecutionErrorKind.LeaseLost => "The lease of the tool step was lost.",
        ToolExecutionErrorKind.Undone => "The tool step was undone or is being undone.",
        ToolExecutionErrorKind.NotFound => "The tool step was not found.",
        ToolExecutionErrorKind.WrongTool => "The step belongs to a different tool, version or user.",
        ToolExecutionErrorKind.ReadOnly => "Read-only mode does not allow executing or undoing a write.",
        ToolExecutionErrorKind.MissingContext => "A journaled tool requires a trusted Toolbox context.",
        ToolExecutionErrorKind.InvalidResult => "The type or content of the result cannot be replayed by the journal.",
        ToolExecutionErrorKind.RecoveryUnavailable => "The tool has no procedure for determining the write result.",
        ToolExecutionErrorKind.UndoUnavailable => "The tool has no compensation procedure.",
        _ => "The state of the tool step is uncertain; the result must be determined in the target system.",
    };
}

/// <summary>Stable keys for the target system, independent of the process, the HTTP request and the model's call_id.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public static class ToolExecutionKeys
{
    public static string Execute(string tenant, string executionId) => Create(tenant, executionId, "execute");
    public static string Undo(string tenant, string executionId) => Create(tenant, executionId, "undo");

    private static string Create(string tenant, string executionId, string phase)
    {
        ExecutionValues.Metadata(tenant, nameof(tenant), 200);
        ExecutionValues.Metadata(executionId, nameof(executionId), 128);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("ziarno-tool-key:1\0"u8);
        Span<byte> length = stackalloc byte[4];
        foreach (var field in new[] { tenant, executionId, phase })
        {
            var bytes = ExecutionValues.Utf8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}

internal static class ExecutionValues
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Metadata(string value, string name, int max)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        if (value.Length > max || value.Any(char.IsControl)) throw new ArgumentException("Invalid execution metadata key.", name);
        Utf8.GetByteCount(value);
        return value;
    }

    internal static void Retention(TimeSpan retention)
    {
        if (retention <= TimeSpan.Zero || retention > TimeSpan.FromDays(365))
            throw new ArgumentOutOfRangeException(nameof(retention), "Retention must be positive and no longer than 365 days.");
    }

    internal static void Lease(TimeSpan lease)
    {
        if (lease <= TimeSpan.Zero || lease > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(lease), "The lease must be positive and no longer than one hour.");
    }
}

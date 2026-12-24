using Microsoft.Extensions.AI;

namespace Ziarno.Tools.Execution;

/// <summary>
/// Explicit journal rules of a single writing tool. The resolver identifies the specific step from the server context,
/// not from the model's call_id or the tool name alone; the application saves this identifier together with its case.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolJournalOptions
{
    public required string Version { get; init; }
    public required Func<ToolContext, AIFunctionArguments, string> ExecutionId { get; init; }
    public required TimeSpan ResultRetention { get; init; }
    /// <summary>
    /// For how long a started execution belongs to its process. After that another process may ask <c>Recover</c> what happened. In a durable agent run
    /// keep it no longer than <c>AgentRunLimits.LeaseDuration</c>, so that a run taken over after a crash does not have to wait for it.
    /// </summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Only determines the result in the target system. Null means an unknown result, never permission to write again.</summary>
    public Func<ToolExecutionContext, CancellationToken, ValueTask<ToolStoredResult?>>? Recover { get; init; }

    /// <summary>Compensation in the target system, with a separate stable key. Returns null, a string, a JsonElement or a <see cref="ToolStoredResult"/>.</summary>
    public Func<ToolExecutionContext, ToolStoredResult, CancellationToken, ValueTask<object?>>? Undo { get; init; }

    /// <summary>Only determines the result of the compensation. Null leaves the uncertainty; the callback does not perform the compensation again.</summary>
    public Func<ToolExecutionContext, CancellationToken, ValueTask<ToolStoredResult?>>? RecoverUndo { get; init; }
}

/// <summary>
/// Call context available outside the model schema. The target system must atomically bind IdempotencyKey to the effect
/// and its result, so that the result determined after an interruption is reliable.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolExecutionContext(ToolContext Caller, ToolExecutionRequest Request, string IdempotencyKey, bool IsUndo)
{
    private static readonly AsyncLocal<ToolExecutionContext?> Ambient = new();
    public static ToolExecutionContext? Current => Ambient.Value;

    internal static IDisposable Enter(ToolExecutionContext context)
    {
        var previous = Ambient.Value;
        Ambient.Value = context;
        return new Restore(previous);
    }

    private sealed class Restore(ToolExecutionContext? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Ambient.Value = previous;
        }
    }
}

/// <summary>Opt-in to durable execution; register the wrapper inside Toolbox.Write.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public static class ToolJournalExtensions
{
    public static JournaledAIFunction WithJournal(this AIFunction function, IToolExecutionJournal journal, ToolJournalOptions options) =>
        new(function, journal, options);
}

using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Audit;

/// <summary>
/// Selects the JSON format of audit events (<see cref="AiAuditEvent"/>) for the whole process: 2 (default, English names) or 1 (Polish names,
/// for applications that already store such a journal). Set it once at startup, here or through <see cref="ZiarnoOptions.AuditSchema"/>
/// (<c>Ziarno:AuditSchema</c>). It does not depend on <see cref="ZiarnoTexts.Language"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public static class AiAuditSchema
{
    private static readonly AsyncLocal<int?> Scoped = new();
    private static volatile int _version = 2;

    /// <summary>Version of the format written from now on. Events that already exist do not change.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is neither 1 nor 2.</exception>
    public static int Version
    {
        get => Scoped.Value ?? _version;
        set => _version = IsKnown(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown audit schema. Allowed: 1 or 2.");
    }

    internal static bool IsKnown(int version) => version is 1 or 2;

    /// <summary>Overrides the version for the current asynchronous flow. For tests, which run in parallel in one process.</summary>
    internal static IDisposable Use(int version)
    {
        var previous = Scoped.Value;
        Scoped.Value = version;
        return new Restore(previous);
    }

    private sealed class Restore(int? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}

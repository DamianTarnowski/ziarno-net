using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Ziarno.Activities;

/// <summary>Activity owner taken from a verified server context, shared by all tenants of that person.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public sealed record AiActivityOwner
{
    private static readonly UTF8Encoding IdEncoding = new(false, true);
    public AiActivityOwner(string application, string user)
    {
        Application = Check(application, nameof(application));
        User = Check(user, nameof(user));
    }

    public string Application { get; }
    public string User { get; }

    private static string Check(string value, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        if (value.Length > 256 || value.Any(char.IsControl)) throw new ArgumentException("Activity owner: at most 256 characters, no control characters.", name);
        try { _ = IdEncoding.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new ArgumentException("The owner identifier contains invalid UTF-16.", name, error); }
        return value;
    }
}

/// <summary>Decision on the right to run an activity; a business refusal is not an exception to retry.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public abstract class AiActivityDecision
{
    private protected AiActivityDecision() { }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Allowed : AiActivityDecision { }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Refused(string reason) : AiActivityDecision
    {
        public string Reason { get; } = AiActivityValues.Reason(reason);
    }
    /// <summary>Permanent closure/deletion of the account, confirmed by an authoritative source of the application; not a temporary suspension.</summary>
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Closed(string reason) : AiActivityDecision
    {
        public string Reason { get; } = AiActivityValues.Reason(reason);
    }
}

/// <summary>Application rule evaluated fresh each time; it checks the durable account state without a membership cache, an LLM or side effects.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public interface IAiActivityOwnerRule
{
    ValueTask<AiActivityDecision> CheckAsync(AiActivityOwner owner, CancellationToken cancellationToken = default);
}

/// <summary>An admitted activity with its lifetime scope, or an explicit refusal before the work starts.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public abstract class AiActivityAdmission
{
    private protected AiActivityAdmission() { }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Accepted(AiActivity activity) : AiActivityAdmission
    {
        public AiActivity Activity { get; } = activity ?? throw new ArgumentNullException(nameof(activity));
    }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Refused(string reason) : AiActivityAdmission
    {
        public string Reason { get; } = AiActivityValues.Reason(reason);
    }
}

/// <summary>Global completion of the registered work, or the number of completions that are still unconfirmed.</summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public abstract class AiActivityDrainResult
{
    private protected AiActivityDrainResult() { }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Drained : AiActivityDrainResult { }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Pending(long activities) : AiActivityDrainResult
    {
        public long Activities { get; } = activities > 0 ? activities : throw new ArgumentOutOfRangeException(nameof(activities));
    }
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class Refused(string reason) : AiActivityDrainResult
    {
        public string Reason { get; } = AiActivityValues.Reason(reason);
    }
}

internal static class AiActivityValues
{
    internal static string Reason(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return reason;
    }
}

/// <summary>
/// Shared admission and cutoff of activities. Every conversation and every task, including its writes and completion hooks, needs a scope.
/// Cancellation or a timeout alone does not count as completion. It does not replace transactions, foreign keys or the durable account rule of the application.
/// </summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public interface IAiActivityCoordinator
{
    ValueTask<AiActivityAdmission> TryBeginAsync(AiActivityOwner owner, CancellationToken cancellationToken = default);
    ValueTask BlockAsync(AiActivityOwner owner, CancellationToken cancellationToken = default);
    ValueTask<AiActivityDrainResult> DrainAsync(AiActivityOwner owner, TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Removes an empty barrier only after a fresh Closed decision from the application. Refused does not lift the barrier. Call it after the account has been permanently closed and its data deleted.</summary>
    ValueTask<AiActivityDecision> ForgetBlockedOwnerAsync(AiActivityOwner owner, CancellationToken cancellationToken = default);
}

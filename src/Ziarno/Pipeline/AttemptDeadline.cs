using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>
/// The time limits that the layers above set for one attempt (the round, <see cref="ZiarnoKeys.TimeoutSeconds"/>). The token of a call looks the
/// same when the caller gives up, and then a client may still take a while to return the exact cost of its answer. A limit has to end the wait
/// also for a client that does not look at its token, so <see cref="OwnProviderChatClient"/> needs to know it.
/// </summary>
internal static class AttemptDeadline
{
    private static readonly AsyncLocal<CancellationToken> Token = new();

    public static CancellationToken Current => Token.Value;

    /// <summary>Holds until the asynchronous method that calls it ends or, for an iterator, until its next update.</summary>
    public static void Set(CancellationToken deadline) => Token.Value = deadline;

    /// <summary>The end of an attempt whose last update came too late for the caller; what the update says about the cost still counts.</summary>
    public static OperationCanceledException Ended(CancellationToken token, ChatResponseUpdate late)
    {
        UsageDetails? usage = null;
        foreach (var content in late.Contents.OfType<UsageContent>())
        {
            (usage ??= new()).Add(content.Details);
        }

        return BilledUsage.Interrupted(new OperationCanceledException(token), ProviderUsageProgress.TakeLate(usage) ? null : usage);
    }
}

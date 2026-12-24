using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// What the error of a response says about its cost: the usage of a response that the provider generated and charged for but Ziarno rejected (for
/// example a tool call cut off by the limit) or of the embedding batches finished before the error, the usage received before a stream broke, and
/// whether the provider ended the response itself. The cost layer takes it from the exception. The same file is linked into the provider packages,
/// like PartialEmbeddings.
/// </summary>
internal static class BilledUsage
{
    private const string Key = "ziarno.chat.billed_usage";
    private const string ReceivedKey = "ziarno.chat.received_usage";
    private const string AnsweredKey = "ziarno.chat.answered";

    /// <summary>The provider ended the response, with <paramref name="usage"/> or without reporting any (null, or an object without a single counter).</summary>
    public static T Attach<T>(T error, UsageDetails? usage) where T : Exception
    {
        if (usage is null or
            {
                InputTokenCount: null, OutputTokenCount: null, TotalTokenCount: null, CachedInputTokenCount: null, ReasoningTokenCount: null,
                AdditionalCounts: null or { Count: 0 },
            })
        {
            error.Data[AnsweredKey] = true;
        }
        else
        {
            error.Data[Key] = usage;
        }

        return error;
    }

    /// <summary>
    /// The stream broke after the provider had reported <paramref name="received"/>: a lower bound of the charge that says nothing about the end of
    /// the response. An error that already carries the usage of the whole response keeps only that.
    /// </summary>
    public static T Interrupted<T>(T error, UsageDetails? received) where T : Exception
    {
        if (Charged(received) && !error.Data.Contains(Key))
        {
            error.Data[ReceivedKey] = received;
        }

        return error;
    }

    /// <summary>The provider reported tokens or a cost of its own; an object with zeros only says nothing about a response in progress.</summary>
    public static bool Charged(UsageDetails? usage) =>
        usage is { InputTokenCount: > 0 } or { OutputTokenCount: > 0 } or { TotalTokenCount: > 0 }
        || usage?.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.ProviderCostNanos) > 0;

    public static UsageDetails? Take(Exception error) => TakeAll(error).Billed;

    public static (UsageDetails? Billed, UsageDetails? Received, bool Answered) TakeAll(Exception error)
    {
        var billed = error.Data[Key] as UsageDetails;
        var all = (billed, billed is null ? error.Data[ReceivedKey] as UsageDetails : null, billed is not null || error.Data.Contains(AnsweredKey));
        error.Data.Remove(Key);
        error.Data.Remove(ReceivedKey);
        error.Data.Remove(AnsweredKey);
        return all;
    }

    /// <summary>Moves everything to the error that replaces <paramref name="from"/>.</summary>
    public static T Move<T>(Exception from, T to) where T : Exception
    {
        var (billed, received, answered) = TakeAll(from);
        if (answered)
        {
            Attach(to, billed);
        }

        return Interrupted(to, received);
    }
}

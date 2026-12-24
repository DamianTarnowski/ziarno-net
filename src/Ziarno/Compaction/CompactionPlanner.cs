using Microsoft.Extensions.AI;

namespace Ziarno.Compaction;

/// <summary>Compaction thresholds after the default values have been resolved.</summary>
internal sealed record CompactionSettings(long ThresholdTokens, long KeepRecentTokens, long StepTokens)
{
    public static CompactionSettings From(CompactionOptions options) => new(
        options.ThresholdTokens,
        options.KeepRecentTokens ?? options.ThresholdTokens / 4,
        options.StepTokens ?? Math.Max(1, options.ThresholdTokens / 4));
}

/// <summary>
/// Compaction plan of one request: the instructions at the top, an estimate for every conversation message and a chain of cut points, that
/// is, consecutive steps from the first one in which compaction can start to the current one (the last = the cut of this request). Empty:
/// no compaction.
/// </summary>
/// <param name="HeadCount">How many instruction messages (system, developer) are at the top.</param>
/// <param name="Cumulative">Estimate from the start of the request to the conversation message with the given index (length = number of conversation messages + 1).</param>
/// <param name="Chain">Cut points in ascending order (indexes of conversation messages; the messages before the cut are summarized).</param>
/// <param name="Ahead">
/// Cut points of the following steps that are already final (step k × Step lies before the end of the history, so no future message can
/// move its cut), used to compute summaries in the background in advance. Also below the threshold: the first summary can be ready before
/// the conversation exceeds the threshold.
/// </param>
internal sealed record CompactionPlan(int HeadCount, long[] Cumulative, IReadOnlyList<int> Chain, IReadOnlyList<int> Ahead)
{
    public long TokensBefore => Cumulative[^1];

    public int Cut => Chain.Count == 0 ? 0 : Chain[^1];

    /// <summary>The current chain and the following steps together (ascending), for computing rolling summaries.</summary>
    public IReadOnlyList<int> All => [.. Chain, .. Ahead];
}

/// <summary>
/// Selection of cut points: a pure function of the history, without a model, so the same history gives the same plan in every instance.
/// A cut lies only at the start of a complete turn (a user message without tool results, when no tool call before it is waiting for a
/// result) and never covers the last turn. Step k: the furthest turn boundary before which the estimate from the start of the request is
/// ≤ k × <see cref="CompactionSettings.StepTokens"/>. Current step: ⌊(estimate − KeepRecent) / Step⌋, so as long as the history grows
/// within one multiple of the step, the cut (and with it the summary and the beginning of the request) does not change.
/// </summary>
internal static class CompactionPlanner
{
    public static bool IsInstruction(ChatMessage message) =>
        message.Role == ChatRole.System || message.Role.Value == "developer";

    /// <summary>A user message without tool results (a candidate for the start of a turn).</summary>
    public static bool IsTurnStart(ChatMessage message) =>
        message.Role == ChatRole.User && !message.Contents.Any(c => c is FunctionResultContent);

    /// <param name="messages">The whole request.</param>
    /// <param name="extraHeadTokens">Instructions outside the messages (of the task and <c>ChatOptions.Instructions</c>); they count toward the threshold.</param>
    /// <param name="settings">Thresholds after the default values have been resolved.</param>
    /// <param name="ahead">Whether to also determine the final cuts of the following steps (<see cref="CompactionPlan.Ahead"/>).</param>
    public static CompactionPlan Plan(IReadOnlyList<ChatMessage> messages, long extraHeadTokens, CompactionSettings settings, bool ahead = false)
    {
        var head = 0;
        while (head < messages.Count && IsInstruction(messages[head]))
        {
            head++;
        }

        var bodyCount = messages.Count - head;
        var cumulative = new long[bodyCount + 1];
        cumulative[0] = extraHeadTokens;
        for (var i = 0; i < head; i++)
        {
            cumulative[0] += CompactionTokens.Estimate(messages[i]);
        }

        // Call → result pairs: a result is matched to the nearest earlier unpaired call with the same identifier (the same identifier may come
        // back in a later turn, as with simple "1", "2"). There is no boundary between the message with the call and the message with its result.
        // A call without a result (interrupted, but still saved by the application) does not form a pair, so it does not block cutting forever.
        // A request for an approval stays together with its answer in the same way: the answer alone would look like an approval of nothing.
        var blocked = new int[bodyCount + 1];
        var requests = new Dictionary<string, int>(StringComparer.Ordinal);
        var unmatched = new Dictionary<string, Stack<int>>(StringComparer.Ordinal);
        for (var i = 0; i < bodyCount; i++)
        {
            foreach (var content in messages[head + i].Contents)
            {
                if (content is FunctionCallContent call)
                {
                    if (!unmatched.TryGetValue(call.CallId ?? "", out var calls))
                    {
                        unmatched[call.CallId ?? ""] = calls = new Stack<int>();
                    }

                    calls.Push(i);
                }
                else if (content is FunctionResultContent result && unmatched.TryGetValue(result.CallId ?? "", out var calls) && calls.Count > 0)
                {
                    var callAt = calls.Pop();
                    blocked[callAt + 1]++;   // boundaries in (callAt, i] are blocked
                    blocked[i + 1]--;
                }
                else if (content is ToolApprovalRequestContent request)
                {
                    requests[request.RequestId] = i;
                }
                else if (content is ToolApprovalResponseContent answer)
                {
                    // An answer whose request is no longer in the history stands in for it: a repeated answer without the first one and its result
                    // would start the tool again.
                    if (!requests.TryAdd(answer.RequestId, i) && requests[answer.RequestId] is var askedAt && askedAt < i)
                    {
                        blocked[askedAt + 1]++;
                        blocked[i + 1]--;
                    }
                }
            }
        }

        var boundaries = new List<int>();
        var previousUser = false;
        var spanning = 0;
        for (var i = 0; i < bodyCount; i++)
        {
            var message = messages[head + i];
            spanning += blocked[i];

            // Several user messages in a row (context + question, a retry) are one turn, with the boundary before the first of them.
            if (IsTurnStart(message) && !previousUser && i > 0 && spanning == 0)
            {
                boundaries.Add(i);
            }

            if (!IsInstruction(message))
            {
                previousUser = IsTurnStart(message);
            }

            cumulative[i + 1] = cumulative[i] + CompactionTokens.Estimate(message);
        }

        var total = cumulative[bodyCount];
        if (boundaries.Count == 0)
        {
            return new CompactionPlan(head, cumulative, [], []);
        }

        // Boundaries lie only at turn starts, so the last turn (with its tool calls and results) always stays verbatim.
        // The current step counts only above the threshold; the last final step is the largest k with k × Step < estimate of the history
        // (future boundaries have an estimate ≥ today's total, so they will not change its cut).
        var current = total <= settings.ThresholdTokens ? 0 : Math.Max(0, (total - settings.KeepRecentTokens) / settings.StepTokens);
        var final = ahead ? Math.Max(0, (total - 1) / settings.StepTokens) : 0;
        var first = Math.Max(1, (settings.ThresholdTokens - settings.KeepRecentTokens) / settings.StepTokens);
        var chain = new List<int>();
        var next = new List<int>();
        var at = 0;   // index in boundaries; the step limit grows, so the search continues from the previous position
        for (var step = first; step <= Math.Max(current, final); step++)
        {
            var limit = step * settings.StepTokens;
            while (at < boundaries.Count && cumulative[boundaries[at]] <= limit)
            {
                at++;
            }

            var last = next.Count > 0 ? next[^1] : chain.Count > 0 ? chain[^1] : 0;
            if (at > 0 && boundaries[at - 1] > last)
            {
                (step <= current ? chain : next).Add(boundaries[at - 1]);
            }
            else if (at == boundaries.Count && step > current)
            {
                break;   // all boundaries used; further steps add nothing (a very long pasted text with a small step)
            }
        }

        return new CompactionPlan(head, cumulative, chain, next);
    }
}

namespace Ziarno;

/// <summary>
/// Compaction of long conversations in a task (<c>Ziarno:Tasks:{task}:Compaction</c>). All thresholds are tokens according to Ziarno's
/// deterministic estimate (<see cref="Compaction.CompactionTokens"/>, without the provider's tokenizer), computed from the request messages
/// including the system messages at the top (without task instructions and <c>ChatOptions.Instructions</c>, which do not move the cut).
/// The estimate does not include tool definitions: with a large catalog, lower <see cref="ThresholdTokens"/> and <see cref="HardLimitTokens"/>
/// by their size. A summary is text: the model no longer sees the images and files from the summarized turns.
/// <code>
/// "Compaction": { "ThresholdTokens": 24000, "KeepRecentTokens": 8000, "StepTokens": 8000, "SummaryTask": "summary" }
/// </code>
/// </summary>
public sealed class CompactionOptions
{
    /// <summary>
    /// Threshold: as long as the estimate of the whole request does not exceed it, the conversation is sent unchanged. Above it, a summary
    /// replaces the oldest complete turns. Must be ≥ <see cref="KeepRecentTokens"/> + <see cref="StepTokens"/>.
    /// </summary>
    public int ThresholdTokens { get; set; }

    /// <summary>
    /// How many of the most recent conversation tokens always stay verbatim (a minimum; between steps it grows up to
    /// <see cref="KeepRecentTokens"/> + <see cref="StepTokens"/>). The last user turn always stays, even if it is longer.
    /// Not set: a quarter of the threshold.
    /// </summary>
    public int? KeepRecentTokens { get; set; }

    /// <summary>
    /// Step by which the cut point moves. The cut lies on a boundary of a complete turn, the furthest one before a multiple of the step.
    /// Between consecutive multiples the request starts the same way (instructions + summary + kept messages), so the provider's prompt cache
    /// hits. A larger step means fewer summaries and fewer cache misses, but longer requests. Not set: a quarter of the threshold.
    /// </summary>
    public int? StepTokens { get; set; }

    /// <summary>
    /// Chat task (an alias from <c>Ziarno:Tasks</c>) that writes the summary, typically on a cheap model; it has its own fallback models,
    /// timeouts, budget and traces. It must not use compaction itself. It receives the conversation content, so the data residency and
    /// <c>Sensitive</c> requirements of the main task apply to its models too.
    /// </summary>
    public string SummaryTask { get; set; } = "";

    /// <summary>Custom summarization instructions (they replace Ziarno's defaults). Not set: the defaults, covering facts, numbers, decisions and open threads.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// Output token limit of the summarization call (including the model's reasoning). Not set: the limit of the summary task.
    /// Ziarno also asks the model for a summary with no more words than about a quarter of this limit.
    /// </summary>
    public int? MaxSummaryTokens { get; set; }

    /// <summary>
    /// When the summary is computed. <see cref="CompactionMode.Background"/> (the default): the request does not wait for a new summary; it is
    /// sent with the previous compaction state (or the full history), and the new summary is computed in the background and takes effect from
    /// the next turn. <see cref="CompactionMode.Inline"/>: the request waits for the summary of the current step.
    /// </summary>
    public CompactionMode Mode { get; set; }

    /// <summary>
    /// Safety limit of background mode: when the request without a new summary would exceed this token estimate, Ziarno waits for the
    /// summary (as in <see cref="CompactionMode.Inline"/> mode) instead of sending a request that is too long. Not set: 2 × the threshold.
    /// Must be greater than <see cref="ThresholdTokens"/>.
    /// </summary>
    public int? HardLimitTokens { get; set; }

    /// <summary>
    /// Prewarming of summaries (on by default): when the conversation passes a multiple of the step, the summary of the next step is computed
    /// in the background right away (its cut will not change any more), so it is ready before it is needed. This includes the first summary,
    /// while still below the threshold. The cost: a conversation that ends just before the threshold has one summary it never uses. False: a
    /// summary is computed only in the step that requires it.
    /// </summary>
    public bool Prewarm { get; set; } = true;
}

/// <summary>When the compaction summary is computed.</summary>
public enum CompactionMode
{
    /// <summary>In the background: the request does not wait; the new summary takes effect from the next turn (default).</summary>
    Background,

    /// <summary>Within the call: the request waits for the summary of the current step.</summary>
    Inline,
}

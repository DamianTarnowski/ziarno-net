namespace Ziarno.Assistant;

/// <summary>
/// Envelope of a feedback report for the application's own backend. The server sets the ID and the original message outside the tool schema;
/// the model may propose the kind and a separate summary. The object itself provides no durability, deduplication, permissions,
/// audit or undo: the application binds the ID to the effect in a transaction and uses the existing WithJournal/Toolbox.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.AssistantContext)]
public sealed class AssistantFeedback
{
    public const int MaxOriginalMessageChars = 16_000;
    public const int MaxModelSummaryChars = 4_000;

    /// <param name="id">Stable identifier of the application action, up to 128 characters, kept on retry; not the model's call_id.</param>
    /// <param name="kind">Kind of up to 64 characters, mapped and validated against the catalog of the application backend.</param>
    /// <param name="originalMessage">The user's exact message from the request, not trimmed or replaced with the model's summary.</param>
    /// <param name="modelSummary">Separate summary from the model; null when there is none.</param>
    /// <param name="context">Snapshot from the time of the report. The backend checks access and the required versions again before a write, replay or undo.</param>
    public AssistantFeedback(string id, string kind, string originalMessage, string? modelSummary, AssistantContextSnapshot context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Id = AssistantValues.Text(id, nameof(id), 128);
        Kind = AssistantValues.Text(kind, nameof(kind), 64);
        OriginalMessage = AssistantValues.Text(originalMessage, nameof(originalMessage), MaxOriginalMessageChars, allowLayout: true);
        ModelSummary = modelSummary is null ? null : AssistantValues.Text(modelSummary, nameof(modelSummary), MaxModelSummaryChars, allowLayout: true);
        Context = context;
    }

    public string Id { get; }
    public string Kind { get; }
    public string OriginalMessage { get; }
    public string? ModelSummary { get; }
    public AssistantContextSnapshot Context { get; }
}

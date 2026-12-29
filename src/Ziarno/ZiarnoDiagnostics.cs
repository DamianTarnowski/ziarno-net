namespace Ziarno;

/// <summary>
/// <c>[Experimental]</c> identifiers. The shape of these areas may still change; a consumer suppresses only the identifiers it uses
/// (<c>NoWarn</c>). Numbers that are missing here are reserved for packages that are not part of this repository yet, so do not reuse
/// them. The file is also compiled into the provider packages (an internal class, without InternalsVisibleTo between packages).
/// </summary>
internal static class ZiarnoDiagnostics
{
    /// <summary>Support contract for provider and store packages (<c>ProviderUsageProgress</c>, <c>ProviderBatchUsage</c>, <c>ModelHealth</c>, <c>BudgetGuard</c>, <c>TokenEstimator</c>, <c>ZiarnoKeys.ThinkingDroppedBlockPrefix</c>).</summary>
    internal const string ProviderKit = "ZIARNO006";

    /// <summary>Evidence of AI operation outcomes and dependency analysis (<c>Ziarno.Evidence</c> and its store implementations).</summary>
    internal const string Evidence = "ZIARNO008";

    /// <summary>Durable tool execution journal (<c>Ziarno.Tools.Execution</c> and its store implementations).</summary>
    internal const string ToolJournal = "ZIARNO009";

    /// <summary>Durable drafts of tool writes (<c>ToolDraft*</c>, <c>Toolbox.ForDrafts</c>, <c>Toolbox.ExecuteDraftAsync</c>).</summary>
    internal const string ToolDrafts = "ZIARNO010";

    /// <summary>Assistant context from the application screen (<c>Ziarno.Assistant</c>).</summary>
    internal const string AssistantContext = "ZIARNO012";

    /// <summary>Stored state of an assistant turn (<c>ZiarnoTurnState</c>).</summary>
    internal const string TurnState = "ZIARNO013";

    /// <summary>Usage aggregate in process memory (<c>AggregateUsageSink</c>).</summary>
    internal const string UsageAggregate = "ZIARNO014";

    /// <summary>Stream executed in the flow context (<c>ZiarnoContext.RunStream</c>).</summary>
    internal const string ContextStream = "ZIARNO015";

    /// <summary>Catalog of typed UI widgets for the model (<c>Ziarno.Ui</c>) and their views.</summary>
    internal const string UiCatalog = "ZIARNO017";

    /// <summary>Content generation to a schema with validators, a critic and a repair loop (<c>Ziarno.Generation</c>).</summary>
    internal const string Generation = "ZIARNO018";

    /// <summary>Video generation and a multi-scene narrator with a timeline (<c>Ziarno.Video</c>, <c>Narration</c>).</summary>
    internal const string Video = "ZIARNO019";

    /// <summary>Tools from MCP servers as untrusted data in <c>Toolbox</c>.</summary>
    internal const string Mcp = "ZIARNO022";

    /// <summary>Activity lifecycle of a person: durable admission, cut-off and waiting for the actual end.</summary>
    internal const string Activities = "ZIARNO026";

    /// <summary>
    /// Entity graph in RAG: entities and relations from documents, expansion of search hits with their graph neighborhood, and shared
    /// entity name keys that handle inflection (<c>Ziarno.Polish.PolishEntityNames</c>).
    /// </summary>
    internal const string RagGraph = "ZIARNO027";

    // Verification of a collected batch before its results are durably stored.
    internal const string BatchManifest = "ZIARNO028";

    internal const string AzureAppServiceIdentity = "ZIARNO030";

    /// <summary>Usage records and budgets in a SQLite file (<c>Ziarno.Usage.Sqlite</c>).</summary>
    internal const string UsageSqlite = "ZIARNO031";

    /// <summary>Durable, checkpointed agent runs that resume after a restart and support human approval (HITL).</summary>
    internal const string DurableRuns = "ZIARNO033";
}

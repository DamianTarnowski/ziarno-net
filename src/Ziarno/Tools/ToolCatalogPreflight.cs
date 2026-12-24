using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Tools;

/// <summary>Provider strict mode rule profile used by <see cref="ToolCatalogPreflight"/>.</summary>
public enum StrictProviderProfile
{
    /// <summary>
    /// OpenAI and Azure OpenAI (Responses / Chat Completions): all fields required, <c>$ref</c> recursion allowed. OpenAI accepts a strict
    /// schema of up to 5000 properties and 10 object levels (measured). The Azure documentation gives 100 and 5 (not measured, so a warning).
    /// </summary>
    OpenAI,

    /// <summary>Anthropic Messages API (Claude): limits on strict tools (20), unions (16) and optional fields (24), no recursion, estimated grammar weight.</summary>
    Anthropic,

    /// <summary>
    /// Gemini (Vertex AI and Gemini API): no strict mode, the schema goes unchanged in <c>parametersJsonSchema</c>, up to 512 tools and
    /// 99 nesting layers (measured on Vertex AI). The <c>MaxStrict*</c> options have no effect here.
    /// </summary>
    Gemini,
}

/// <summary>Severity of an issue reported by <see cref="ToolCatalogPreflight"/>.</summary>
public enum ToolCatalogIssueSeverity
{
    /// <summary>Diagnostic information.</summary>
    Info,

    /// <summary>Warning: the request goes through or works in a degraded way, but needs attention (for example a write tool without strict, or a high grammar weight).</summary>
    Warning,

    /// <summary>Error: the provider will reject the catalog (for example an invalid or duplicate name), or the <see cref="ToolCatalogPreflightOptions.RequireAllWritesStrict"/> requirement is violated.</summary>
    Error,
}

/// <summary>Outcome of qualifying a single tool for strict mode in <see cref="ToolCatalogPreflight"/>.</summary>
public enum ToolStrictDisposition
{
    /// <summary>The tool qualifies for strict mode and fits its budget.</summary>
    Strict,

    /// <summary>The tool schema does not meet the provider's strict mode rules (for example a dictionary with open <c>additionalProperties</c>, or recursion on Anthropic).</summary>
    IncompatibleSchema,

    /// <summary>The schema is strict-compatible, but the tool fell outside the strict tool count limit (<see cref="ToolCatalogPreflightOptions.MaxStrictTools"/>).</summary>
    DemotedByCountLimit,

    /// <summary>The schema is strict-compatible, but did not fit the total complexity budget (unions or optional fields).</summary>
    DemotedByComplexityBudget,

    /// <summary>
    /// The provider has no strict mode (Gemini), or the catalog goes without it (<see cref="ToolCatalogPreflightOptions.StrictTools"/> = false):
    /// the schema is a hint for the model, not a guarantee of the arguments.
    /// </summary>
    NotSupportedByProvider,
}

/// <summary>A single warning or error found while analyzing a tool catalog.</summary>
public sealed record ToolCatalogIssue(
    ToolCatalogIssueSeverity Severity,
    string Code,
    string? ToolName,
    string Message);

/// <summary>Analysis result for one tool in the catalog.</summary>
public sealed record ToolCatalogEntryReport(
    string Name,
    bool Writes,
    bool Priority,
    ToolStrictDisposition Disposition,
    int PropertyCount,
    int UnionParameters,
    int OptionalParameters,
    int EstimatedGrammarWeight,
    bool StrictCompatible);

/// <summary>Settings of the offline tool catalog analysis (<see cref="ToolCatalogPreflight"/>).</summary>
public sealed record ToolCatalogPreflightOptions
{
    /// <summary>Provider profile (default <see cref="StrictProviderProfile.Anthropic"/>, which has the strictest budget limits).</summary>
    public StrictProviderProfile Profile { get; init; } = StrictProviderProfile.Anthropic;

    /// <summary>
    /// Limit of strict tools per request; <c>null</c> means the profile default (20 for Anthropic, 0 = no fixed limit for OpenAI);
    /// <c>0</c> means no count limit. The analysis does not know the model: for Claude newer than 5.5 pass 256 and set the field limits to <c>0</c>.
    /// </summary>
    public int? MaxStrictTools { get; init; }

    /// <summary>
    /// Total limit of union fields (<c>anyOf</c>/<c>oneOf</c>/type array) in strict schemas; <c>null</c> means the profile default
    /// (16 for Anthropic, 0 = no limit for OpenAI); <c>0</c> means no limit.
    /// </summary>
    public int? MaxStrictUnionParameters { get; init; }

    /// <summary>
    /// Total limit of optional fields (not in <c>required</c>) in strict schemas; <c>null</c> means the profile default
    /// (24 for Anthropic, 0 = no limit for OpenAI); <c>0</c> means no limit.
    /// </summary>
    public int? MaxStrictOptionalParameters { get; init; }

    /// <summary>
    /// Warning threshold for the total estimated grammar weight of strict tools (the limit measured on Anthropic is about 72–74 for flat
    /// schemas); <c>null</c> means 72 for Anthropic and 0 (off) for OpenAI; <c>0</c> means no warning.
    /// </summary>
    public int? GrammarWeightWarningThreshold { get; init; }

    /// <summary>
    /// Ordered list of tool names that get strict mode first (the counterpart of <see cref="ZiarnoKeys.StrictToolPriority"/> in chat options).
    /// Tools marked directly with the <see cref="ZiarnoKeys.StrictToolPriority"/> key in <c>AdditionalProperties</c> come right after the list.
    /// </summary>
    public IReadOnlyList<string>? StrictToolPriority { get; init; }

    /// <summary>
    /// Additional write tool names (for <see cref="AITool"/> lists that do not come from <see cref="Toolbox"/>). Tools from
    /// <see cref="Toolbox.Preflight"/>, <see cref="Toolbox.For"/>, <see cref="GeneratedAIFunction"/>, <c>WithJournal</c> and
    /// <see cref="ApprovalRequiredAIFunction"/> are recognized automatically.
    /// </summary>
    public IReadOnlyCollection<string>? WriteToolNames { get; init; }

    /// <summary>Optional structured response format (<see cref="ChatResponseFormatJson"/>), counted before the tools in the Anthropic budget.</summary>
    public ChatResponseFormat? ResponseFormat { get; init; }

    /// <summary>
    /// Whether the tools go to OpenAI/Azure in strict mode (default: yes). <c>false</c> describes a catalog sent with
    /// <see cref="ZiarnoKeys.StrictTools"/> = false: the size limits of a strict schema do not apply to the tools. The response format is always checked.
    /// </summary>
    public bool StrictTools { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, every write tool without the <see cref="ToolStrictDisposition.Strict"/> guarantee is reported as
    /// <see cref="ToolCatalogIssueSeverity.Error"/> instead of a warning (an "all writes strict" assertion for CI).
    /// </summary>
    public bool RequireAllWritesStrict { get; init; }
}

/// <summary>Report of the offline tool catalog analysis (<see cref="ToolCatalogPreflight"/>).</summary>
public sealed record ToolCatalogReport(
    StrictProviderProfile Profile,
    int TotalTools,
    int StrictToolsCount,
    int NonStrictToolsCount,
    int TotalUnionParameters,
    int TotalOptionalParameters,
    int TotalStrictGrammarWeight,
    bool ResponseFormatStrict,
    IReadOnlyList<ToolCatalogEntryReport> Tools,
    IReadOnlyList<ToolCatalogIssue> Issues)
{
    /// <summary>Whether the report contains at least one error (<see cref="ToolCatalogIssueSeverity.Error"/>).</summary>
    public bool HasErrors => Issues.Any(i => i.Severity == ToolCatalogIssueSeverity.Error);

    /// <summary>Whether the report contains at least one warning (<see cref="ToolCatalogIssueSeverity.Warning"/>).</summary>
    public bool HasWarnings => Issues.Any(i => i.Severity == ToolCatalogIssueSeverity.Warning);

    /// <summary>No errors and no warnings.</summary>
    public bool IsClean => !HasErrors && !HasWarnings;

    /// <summary>Write tools that did not get strict mode.</summary>
    public IEnumerable<ToolCatalogEntryReport> DemotedWriteTools =>
        Tools.Where(t => t.Writes && t.Disposition != ToolStrictDisposition.Strict);

    /// <summary>Short report summary (for CI test messages and logs).</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"Preflight ({Profile}): tools {TotalTools}, strict {StrictToolsCount}, non-strict {NonStrictToolsCount}, " +
            $"unions {TotalUnionParameters}, optional {TotalOptionalParameters}, grammar weight {TotalStrictGrammarWeight}");
        if (!ResponseFormatStrict)
        {
            sb.Append(", response format not strict");
        }

        if (Issues.Count == 0)
        {
            sb.Append(" — no issues.");
            return sb.ToString();
        }

        sb.Append(CultureInfo.InvariantCulture, $" — issues ({Issues.Count}): ");
        sb.Append(string.Join("; ", Issues.Select(i =>
            i.ToolName is { Length: > 0 } name
                ? $"[{i.Severity}] {i.Code} ({name}): {i.Message}"
                : $"[{i.Severity}] {i.Code}: {i.Message}")));
        return sb.ToString();
    }
}

/// <summary>
/// Offline analyzer of the tool catalog and the strict schema budget, for use before deployment.
/// It reproduces exactly the <see cref="StrictSchema"/> transformation rules,
/// the <see cref="ZiarnoKeys.StrictToolPriority"/> order, the Anthropic complexity budget (20 strict tools,
/// 16 union fields, 24 optional fields, shared with structured output) and the grammar weight estimate, without calling the API.
/// For OpenAI and Gemini it checks the schema size limits above which the provider rejects the request.
/// </summary>
public static partial class ToolCatalogPreflight
{
    /// <summary>Default limit of strict tools in the Anthropic API (20).</summary>
    public const int DefaultAnthropicMaxStrictTools = 20;

    /// <summary>Default total limit of union fields in strict schemas in the Anthropic API (16).</summary>
    public const int DefaultAnthropicMaxUnionParameters = 16;

    /// <summary>Default total limit of optional fields in strict schemas in the Anthropic API (24).</summary>
    public const int DefaultAnthropicMaxOptionalParameters = 24;

    /// <summary>Approximate warning threshold for the total strict grammar weight on Anthropic (measured: about 72–74 for flat schemas).</summary>
    public const int DefaultAnthropicGrammarWeightWarningThreshold = 72;

    // Limits measured in December 2026 on gpt-6-luna and on gemini-3.6-flash in Vertex AI:
    // the limit itself was accepted, one more was HTTP 400.
    private const int OpenAIMaxProperties = 5000;
    private const int OpenAIMaxNesting = 10;
    private const int GeminiMaxTools = 512;
    private const int GeminiMaxLayers = 99;

    // From the OpenAI documentation only: gpt-6-luna accepted 20,000 values and 400,000 characters; other models and Azure were not tested.
    private const int OpenAIDocumentedEnumValues = 1000;
    private const int OpenAIDocumentedText = 120_000;
    private const int OpenAILargeEnumValues = 250;
    private const int OpenAIDocumentedLargeEnumText = 15_000;

    // From the Azure OpenAI documentation only (structured outputs), not measured.
    private const int AzureDocumentedProperties = 100;
    private const int AzureDocumentedNesting = 5;

    // An estimate fitted to the measurement: characters of the names + 18 per text field, 11 per other field; accepted up to 5786, rejected from 5850.
    private const int GeminiResponseSchemaWeight = 5800;

    // The first 42 tools of a real application catalog (302 properties) were accepted in ANY mode, 45 of them (324) were not.
    private const int GeminiRequiredModeProperties = 302;

    // Matches AnthropicRequest.Unsupported (12 keywords removed in strict mode).
    private static readonly HashSet<string> AnthropicUnsupportedKeywords = new(StringComparer.Ordinal)
    {
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength",
        "minItems", "maxItems", "uniqueItems", "minProperties", "maxProperties",
    };

    /// <summary>Analyzes the whole catalog registered in a <see cref="Toolbox"/> (recognizes write tools automatically).</summary>
    public static ToolCatalogReport Analyze(Toolbox toolbox, ToolCatalogPreflightOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(toolbox);
        var entries = toolbox.Entries;
        var writes = new HashSet<string>(StringComparer.Ordinal);
        if (options?.WriteToolNames is { } extraWrites)
        {
            foreach (var name in extraWrites)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    writes.Add(name.Trim());
                }
            }
        }

        var tools = new List<AITool>(entries.Count);
        foreach (var (function, isWrite, _) in entries)
        {
            tools.Add(function);
            if (isWrite)
            {
                writes.Add(function.Name);
            }
        }

        var effectiveOptions = (options ?? new ToolCatalogPreflightOptions()) with { WriteToolNames = writes };
        return Analyze(tools, effectiveOptions);
    }

    /// <summary>Analyzes a list of <see cref="AITool"/> tools (for example a profile selected from <see cref="Toolbox.For"/> before a chat call).</summary>
    public static ToolCatalogReport Analyze(IEnumerable<AITool> tools, ToolCatalogPreflightOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        options ??= new ToolCatalogPreflightOptions();
        ValidateOptions(options);

        var isAnthropic = options.Profile == StrictProviderProfile.Anthropic;
        var isGemini = options.Profile == StrictProviderProfile.Gemini;
        var maxTools = options.MaxStrictTools ?? (isAnthropic ? DefaultAnthropicMaxStrictTools : 0);
        var maxUnions = options.MaxStrictUnionParameters ?? (isAnthropic ? DefaultAnthropicMaxUnionParameters : 0);
        var maxOptional = options.MaxStrictOptionalParameters ?? (isAnthropic ? DefaultAnthropicMaxOptionalParameters : 0);
        var grammarWarn = options.GrammarWeightWarningThreshold ?? (isAnthropic ? DefaultAnthropicGrammarWeightWarningThreshold : 0);

        var issues = new List<ToolCatalogIssue>();
        var functions = new List<AIFunctionDeclaration>();
        foreach (var tool in tools)
        {
            switch (tool)
            {
                case null:
                    issues.Add(new(
                        ToolCatalogIssueSeverity.Error,
                        "null_tool",
                        null,
                        "The tool list contains an empty element (null)."));
                    break;
                case AIFunctionDeclaration fn:
                    functions.Add(fn);
                    break;
                case HostedWebSearchTool:
                    // Supported by the Anthropic Messages API and OpenAI/Azure Responses (no strict schema of its own).
                    break;
                default:
                    issues.Add(new(
                        ToolCatalogIssueSeverity.Error,
                        "unsupported_tool_type",
                        tool.Name,
                        $"A tool of type {tool.GetType().Name} is not supported by the provider ({options.Profile}) and will cause NotSupportedException."));
                    break;
            }
        }

        var explicitWrites = new HashSet<string>(StringComparer.Ordinal);
        if (options.WriteToolNames is { } writeNames)
        {
            foreach (var name in writeNames)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    explicitWrites.Add(name.Trim());
                }
            }
        }

        var priorityList = NormalizePriority(options.StrictToolPriority);
        var seenExact = new HashSet<string>(StringComparer.Ordinal);
        var seenFolded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fn in functions)
        {
            var name = fn.Name ?? "";
            CheckToolName(options.Profile, name, issues);

            if (!seenExact.Add(name))
            {
                issues.Add(new(
                    ToolCatalogIssueSeverity.Error,
                    "duplicate_tool_name",
                    name,
                    $"Duplicate tool name '{name}'. Providers reject a list with duplicates (HTTP 400)."));
            }
            else if (seenFolded.TryGetValue(name, out var existing) && !string.Equals(existing, name, StringComparison.Ordinal))
            {
                issues.Add(new(
                    ToolCatalogIssueSeverity.Warning,
                    "case_colliding_tool_name",
                    name,
                    $"The tool name '{name}' differs from '{existing}' only in letter case."));
            }
            else
            {
                seenFolded[name] = name;
            }
        }

        foreach (var priorityName in priorityList)
        {
            if (!seenExact.Contains(priorityName))
            {
                issues.Add(new(
                    ToolCatalogIssueSeverity.Warning,
                    "unknown_priority_tool",
                    priorityName,
                    $"The tool '{priorityName}' from the StrictToolPriority list does not exist in the analyzed catalog (possible typo)."));
            }
        }

        // Complexity budget: structured output (if any) goes first, exactly as in AnthropicRequest.Build.
        var usedUnions = 0;
        var usedOptional = 0;
        var responseFormatStrict = true;
        if (options.ResponseFormat is ChatResponseFormatJson jsonFormat)
        {
            if (jsonFormat.Schema is not { } responseSchema)
            {
                responseFormatStrict = false;
                issues.Add(new(
                    ToolCatalogIssueSeverity.Warning,
                    "response_format_without_schema",
                    null,
                    "ChatResponseFormatJson has no JSON schema. The provider will use loose JSON mode without a structure guarantee."));
            }
            else if (isGemini)
            {
                var geminiSchema = TryParseObject(responseSchema);
                CheckGeminiSchema(geminiSchema, null, issues);
                CheckGeminiResponseComplexity(geminiSchema, issues);
            }
            else
            {
                var strictFormat = CreateStrictSchema(responseSchema, isAnthropic);
                if (!isAnthropic)
                {
                    CheckOpenAISchema(strictFormat, null, issues);
                }

                if (strictFormat is null)
                {
                    responseFormatStrict = false;
                    issues.Add(new(
                        ToolCatalogIssueSeverity.Warning,
                        "response_format_not_strict",
                        null,
                        isAnthropic
                            ? "The ChatResponseFormat schema does not meet the Anthropic strict mode rules. The provider will fall back to an instruction."
                            : "The ChatResponseFormat schema does not meet the OpenAI strict mode rules. The provider will send text.format with strict: false."));
                }
                else if (isAnthropic || maxUnions > 0 || maxOptional > 0)
                {
                    var (formatUnions, formatOptional) = MeasureComplexity(strictFormat);
                    if (FitsBudget(usedUnions, usedOptional, formatUnions, formatOptional, maxUnions, maxOptional))
                    {
                        usedUnions += formatUnions;
                        usedOptional += formatOptional;
                    }
                    else
                    {
                        responseFormatStrict = false;
                        issues.Add(new(
                            ToolCatalogIssueSeverity.Warning,
                            "response_format_not_strict",
                            null,
                            string.Create(CultureInfo.InvariantCulture,
                                $"The ChatResponseFormat schema exceeds the complexity budget (unions {formatUnions}/{maxUnions}, optional {formatOptional}/{maxOptional}).")));
                    }
                }
            }
        }

        // Schema analysis of every tool (identical to ResponsesRequest / AnthropicRequest).
        var items = new List<AnalyzedTool>(functions.Count);
        for (var i = 0; i < functions.Count; i++)
        {
            var fn = functions[i];
            var name = fn.Name ?? "";
            var strictNode = isGemini || (!isAnthropic && StrictSchema.HasParameterThatCanOnlyBeOmitted(fn.JsonSchema))
                ? null
                : CreateStrictSchema(fn.JsonSchema, isAnthropic);
            var rawNode = strictNode ?? TryParseObject(fn.JsonSchema);
            if (isGemini)
            {
                CheckGeminiSchema(rawNode, name, issues);
            }
            else if (!isAnthropic && options.StrictTools)
            {
                // The limits apply only to schemas sent as strict; without strict OpenAI accepts larger ones.
                CheckOpenAISchema(strictNode, name, issues);
            }

            var (unions, optional) = MeasureComplexity(rawNode);
            var props = CountProperties(rawNode);
            var weight = strictNode is not null ? Math.Max(1, (2 * props) + unions - 2) : 0;
            var writes = IsWriteTool(fn, name, explicitWrites);
            var listedIndex = priorityList.IndexOf(name);
            var marked = IsMarkedPriority(fn);
            var priority = listedIndex >= 0 || marked;
            items.Add(new AnalyzedTool(fn, name, i, writes, priority, listedIndex, marked, strictNode is not null, props, unions, optional, weight));
        }

        if (isGemini)
        {
            CheckGeminiCatalog(functions.Count, items.Sum(t => t.Properties), issues);
        }

        // Ranking identical to AnthropicRequest.RankStrictTools: priority list -> marked -> rest (ascending by weight, name, index).
        // Gemini has no strict mode, and an OpenAI catalog with StrictTools = false goes without it: no tool has the guarantee then.
        var sendsStrict = isAnthropic || (!isGemini && options.StrictTools);
        var compatible = items.Where(t => t.StrictCompatible && sendsStrict).ToList();
        var ranked = isAnthropic
            ? [.. compatible
                .OrderBy(t => t.ListedIndex >= 0 ? t.ListedIndex : t.MarkedPriority ? priorityList.Count : priorityList.Count + 1)
                .ThenBy(t => t.ListedIndex >= 0 ? 0 : t.Weight)
                .ThenBy(t => t.ListedIndex >= 0 ? "" : t.Name, StringComparer.Ordinal)
                .ThenBy(t => t.Index)]
            : compatible;

        var dispositions = new Dictionary<int, ToolStrictDisposition>(functions.Count);
        foreach (var item in items)
        {
            if (!item.StrictCompatible || !sendsStrict)
            {
                dispositions[item.Index] = sendsStrict ? ToolStrictDisposition.IncompatibleSchema : ToolStrictDisposition.NotSupportedByProvider;
            }
        }

        var strictSlots = 0;
        var strictGrammarWeight = 0;
        var hasComplexityDemotion = false;
        foreach (var item in ranked)
        {
            if (maxTools > 0 && strictSlots >= maxTools)
            {
                dispositions[item.Index] = ToolStrictDisposition.DemotedByCountLimit;
            }
            else if (!FitsBudget(usedUnions, usedOptional, item.Unions, item.Optional, maxUnions, maxOptional))
            {
                // As in AnthropicRequest.Build: a tool rejected for complexity does not take a slot in the count limit.
                dispositions[item.Index] = ToolStrictDisposition.DemotedByComplexityBudget;
                hasComplexityDemotion = true;
            }
            else
            {
                dispositions[item.Index] = ToolStrictDisposition.Strict;
                strictSlots++;
                usedUnions += item.Unions;
                usedOptional += item.Optional;
                strictGrammarWeight += item.Weight;
            }
        }

        // Build the per-tool report (in catalog order) and the issues.
        var reports = new List<ToolCatalogEntryReport>(items.Count);
        foreach (var item in items)
        {
            var disposition = dispositions[item.Index];
            reports.Add(new ToolCatalogEntryReport(
                item.Name,
                item.Writes,
                item.Priority,
                disposition,
                item.Properties,
                item.Unions,
                item.Optional,
                item.Weight,
                item.StrictCompatible));

            switch (disposition)
            {
                case ToolStrictDisposition.IncompatibleSchema:
                    issues.Add(new(
                        item.Writes && options.RequireAllWritesStrict ? ToolCatalogIssueSeverity.Error : ToolCatalogIssueSeverity.Warning,
                        "schema_not_strict",
                        item.Name,
                        $"The schema of tool '{item.Name}' does not meet the strict mode rules of the {options.Profile} profile. It will be sent without a schema guarantee."));
                    break;
                case ToolStrictDisposition.DemotedByCountLimit:
                    issues.Add(new(
                        item.Writes && options.RequireAllWritesStrict ? ToolCatalogIssueSeverity.Error : ToolCatalogIssueSeverity.Warning,
                        "strict_tool_count_exceeded",
                        item.Name,
                        string.Create(CultureInfo.InvariantCulture,
                            $"The tool '{item.Name}' fell outside the limit of {maxTools} strict tools.")));
                    break;
                case ToolStrictDisposition.DemotedByComplexityBudget:
                    issues.Add(new(
                        item.Writes && options.RequireAllWritesStrict ? ToolCatalogIssueSeverity.Error : ToolCatalogIssueSeverity.Warning,
                        "strict_complexity_exceeded",
                        item.Name,
                        string.Create(CultureInfo.InvariantCulture,
                            $"The tool '{item.Name}' did not fit the complexity budget (unions {item.Unions}, optional {item.Optional}).")));
                    break;
            }

            // When the whole catalog goes without strict, a note at every write tool would add nothing, unless the application requires strict.
            if (item.Writes && disposition != ToolStrictDisposition.Strict && (sendsStrict || options.RequireAllWritesStrict))
            {
                issues.Add(new(
                    options.RequireAllWritesStrict ? ToolCatalogIssueSeverity.Error : ToolCatalogIssueSeverity.Warning,
                    "write_tool_not_strict",
                    item.Name,
                    $"The write tool '{item.Name}' has no strict mode guarantee ({disposition})."));
            }
        }

        var exceedsAnthropicStrictPressure = isAnthropic
            && ((maxTools > 0 && compatible.Count > maxTools)
                || hasComplexityDemotion
                || (grammarWarn > 0 && strictGrammarWeight > grammarWarn));
        if (exceedsAnthropicStrictPressure)
        {
            var unprioritizedWrites = items.Where(t => t.Writes && t.StrictCompatible && !t.Priority).Select(t => t.Name).ToList();
            if (unprioritizedWrites.Count > 0)
            {
                issues.Add(new(
                    ToolCatalogIssueSeverity.Warning,
                    "write_tool_missing_priority",
                    null,
                    $"The catalog exceeds the Anthropic strict budget or weight threshold, and these strict-compatible write tools are not on the ZiarnoKeys.StrictToolPriority list: {string.Join(", ", unprioritizedWrites)}."));
            }
        }

        if (isAnthropic && grammarWarn > 0 && strictGrammarWeight > grammarWarn)
        {
            issues.Add(new(
                ToolCatalogIssueSeverity.Warning,
                "grammar_weight_advisory",
                null,
                string.Create(CultureInfo.InvariantCulture,
                    $"The total estimated grammar weight of strict tools ({strictGrammarWeight}) exceeds the approximate threshold {grammarWarn}. The Anthropic API may reject the request with error 400 and trigger Recover. Consider a smaller tool profile or a lower MaxStrictTools.")));
        }

        var strictCount = reports.Count(r => r.Disposition == ToolStrictDisposition.Strict);
        return new ToolCatalogReport(
            options.Profile,
            reports.Count,
            strictCount,
            reports.Count - strictCount,
            usedUnions,
            usedOptional,
            strictGrammarWeight,
            responseFormatStrict,
            reports,
            issues);
    }

    private static void CheckToolName(StrictProviderProfile profile, string name, List<ToolCatalogIssue> issues)
    {
        var (valid, rule) = profile switch
        {
            StrictProviderProfile.OpenAI => (ValidOpenAIToolName().IsMatch(name), "OpenAI pattern ^[a-zA-Z0-9_-]{1,128}$"),
            StrictProviderProfile.Gemini => (ValidGeminiToolName().IsMatch(name), "Gemini pattern ^[a-zA-Z_][a-zA-Z0-9_.:-]{0,127}$"),
            _ => (ValidToolName().IsMatch(name), "provider pattern ^[a-zA-Z0-9_-]{1,64}$"),
        };
        if (!valid)
        {
            issues.Add(new(ToolCatalogIssueSeverity.Error, "invalid_tool_name", name, $"The tool name '{name}' does not match the {rule}."));
        }
        else if (profile == StrictProviderProfile.OpenAI && name.Length > 64)
        {
            issues.Add(new(
                ToolCatalogIssueSeverity.Warning,
                "long_tool_name",
                name,
                string.Create(CultureInfo.InvariantCulture,
                    $"The tool name '{name}' has {name.Length} characters: the OpenAI Responses API accepts up to 128, but Chat Completions and other providers (a fallback model) may have a limit of 64.")));
        }
    }

    /// <summary>Limits of an OpenAI strict schema; <paramref name="tool"/> = <c>null</c> means the response format.</summary>
    private static void CheckOpenAISchema(JsonNode? schema, string? tool, List<ToolCatalogIssue> issues)
    {
        if (schema is null)
        {
            return;
        }

        var size = OpenAISchemaSize.Measure(schema);
        var subject = tool is null ? "The ChatResponseFormat schema" : $"The schema of tool '{tool}'";
        var remedy = tool is null ? "split the response into smaller schemas" : "split the tool or send the catalog without strict (ZiarnoKeys.StrictTools = false, and ToolCatalogPreflightOptions.StrictTools = false in the analysis)";
        if (size.Properties > OpenAIMaxProperties)
        {
            Add(ToolCatalogIssueSeverity.Error, "schema_properties_exceeded",
                $"{subject} has {size.Properties} properties, and OpenAI in strict mode accepts up to {OpenAIMaxProperties} per schema (HTTP 400): {remedy}.");
        }

        if (size.Nesting > OpenAIMaxNesting)
        {
            Add(ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded",
                $"{subject} has {size.Nesting} levels of nested objects, and OpenAI in strict mode accepts up to {OpenAIMaxNesting} (HTTP 400): flatten it, {remedy}.");
        }

        if (size.Properties <= OpenAIMaxProperties && size.Nesting <= OpenAIMaxNesting
            && (size.Properties > AzureDocumentedProperties || size.Nesting > AzureDocumentedNesting))
        {
            Add(ToolCatalogIssueSeverity.Warning, "schema_size_over_azure_documented",
                $"{subject} has {size.Properties} properties and {size.Nesting} object levels; OpenAI accepts that, but the Azure OpenAI documentation gives a limit of {AzureDocumentedProperties} properties and {AzureDocumentedNesting} levels (not measured).");
        }

        if (size.EnumValues > OpenAIDocumentedEnumValues)
        {
            Add(ToolCatalogIssueSeverity.Warning, "schema_enum_values_over_documented",
                $"{subject} has {size.EnumValues} enum values, and the OpenAI documentation gives a limit of {OpenAIDocumentedEnumValues} per schema (gpt-6-luna accepted more, other models may reject it).");
        }

        if (size.LargeEnumText > OpenAIDocumentedLargeEnumText)
        {
            Add(ToolCatalogIssueSeverity.Warning, "schema_enum_text_over_documented",
                $"{subject} has an enum with more than {OpenAILargeEnumValues} values and a total length of {size.LargeEnumText} characters, and the OpenAI documentation gives a limit of {OpenAIDocumentedLargeEnumText} (gpt-6-luna accepted more, other models may reject it).");
        }

        if (size.Text > OpenAIDocumentedText)
        {
            Add(ToolCatalogIssueSeverity.Warning, "schema_text_over_documented",
                $"{subject} has {size.Text} characters in field names and enum/const values, and the OpenAI documentation gives a limit of {OpenAIDocumentedText} (gpt-6-luna accepted more, other models may reject it).");
        }

        void Add(ToolCatalogIssueSeverity severity, string code, FormattableString message) =>
            issues.Add(new(severity, code, tool, message.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Vertex AI has a limit of 100 Protocol Buffers layers per request; the request itself takes the first three. It also applies to <c>responseJsonSchema</c>.
    /// </summary>
    private static void CheckGeminiSchema(JsonNode? schema, string? tool, List<ToolCatalogIssue> issues)
    {
        var layers = 3 + Layers(schema);
        if (layers <= GeminiMaxLayers)
        {
            return;
        }

        var subject = tool is null ? "The ChatResponseFormat schema" : $"The schema of tool '{tool}'";
        issues.Add(new(
            ToolCatalogIssueSeverity.Error,
            "schema_nesting_exceeded",
            tool,
            string.Create(CultureInfo.InvariantCulture,
                $"{subject} has {layers} nesting layers, and Gemini accepts up to {GeminiMaxLayers} (about 15 objects one inside another; HTTP 400 without a reason): flatten it or move parts to $defs.")));

        // A non-empty object is 3 layers, a non-empty array 2, an empty object and an empty array 1.
        static int Layers(JsonNode? node) => node switch
        {
            JsonObject { Count: 0 } or JsonArray { Count: 0 } => 1,
            JsonObject obj => 3 + obj.Max(p => Layers(p.Value)),
            JsonArray array => 2 + array.Max(Layers),
            _ => 0,
        };
    }

    /// <summary>
    /// Gemini compiles the response schema into an automaton with a limited number of states. The documentation gives no number, so this is
    /// an estimate (too low for enums, patterns and constrained fields) and only a warning.
    /// </summary>
    private static void CheckGeminiResponseComplexity(JsonNode? schema, List<ToolCatalogIssue> issues)
    {
        var properties = 0;
        var weight = 0;
        VisitSchema(schema, node =>
        {
            if (node["properties"] is JsonObject fields)
            {
                properties += fields.Count;
                weight += fields.Sum(p => p.Key.Length + (IsText(p.Value is JsonObject field ? field["type"] : null) ? 18 : 11));
            }
        });
        if (weight > GeminiResponseSchemaWeight)
        {
            issues.Add(new(
                ToolCatalogIssueSeverity.Warning,
                "response_schema_complexity",
                null,
                string.Create(CultureInfo.InvariantCulture,
                    $"The ChatResponseFormat schema has {properties} properties with an estimated complexity of {weight}; gemini-3.6-flash rejected response schemas from about {GeminiResponseSchemaWeight} (HTTP 400 without a reason): shorten the field names or split the response.")));
        }

        // A string? field of a C# record has "type": ["string","null"].
        static bool IsText(JsonNode? type) => Str(type) == "string" || (type is JsonArray types && types.Any(t => Str(t) == "string"));
    }

    private static void CheckGeminiCatalog(int count, int properties, List<ToolCatalogIssue> issues)
    {
        if (count > GeminiMaxTools)
        {
            issues.Add(new(
                ToolCatalogIssueSeverity.Error,
                "tool_count_exceeded",
                null,
                string.Create(CultureInfo.InvariantCulture,
                    $"The catalog has {count} tools, and Gemini accepts up to {GeminiMaxTools} function declarations per request (HTTP 400).")));
        }

        // The analysis does not know the tool mode of the request, and the default (automatic) one has no such limit, so this is information only.
        if (properties > GeminiRequiredModeProperties)
        {
            issues.Add(new(
                ToolCatalogIssueSeverity.Info,
                "required_mode_complexity",
                null,
                string.Create(CultureInfo.InvariantCulture,
                    $"The catalog has {properties} properties. In automatic mode this does not matter, but with a forced tool call (ChatToolMode.RequireAny) gemini-3.6-flash rejected an application catalog with 324 properties (45 tools) and accepted one with {GeminiRequiredModeProperties} (42 tools).")));
        }
    }

    /// <summary>Calls <paramref name="visit"/> for every subschema; fields named like keywords are not mistaken for keywords.</summary>
    private static void VisitSchema(JsonNode? node, Action<JsonObject> visit)
    {
        switch (node)
        {
            case JsonObject schema:
                visit(schema);
                foreach (var (key, child) in schema)
                {
                    if (key is "properties" or "$defs" or "definitions" or "patternProperties" && child is JsonObject named)
                    {
                        foreach (var (_, subschema) in named)
                        {
                            VisitSchema(subschema, visit);
                        }
                    }
                    else if (key is not ("enum" or "const" or "default" or "examples" or "required"))
                    {
                        VisitSchema(child, visit);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    VisitSchema(item, visit);
                }

                break;
        }
    }

    /// <summary>Size of a strict schema, counted the way OpenAI counts it (checked against its HTTP 400 messages).</summary>
    /// <param name="Properties">Properties of the root with the nested ones and all <c>anyOf</c> branches, or of the largest definition in <c>$defs</c>.</param>
    /// <param name="Nesting">Objects with properties one inside another; arrays and <c>anyOf</c> are not a level, and every definition counts from the start.</param>
    /// <param name="EnumValues">All <c>enum</c> values in the schema, including <c>null</c>.</param>
    /// <param name="LargeEnumText">Longest total length of the values of one <c>enum</c> with more than 250 items (code points).</param>
    /// <param name="Text">Names of properties and definitions, and the texts of <c>enum</c> and <c>const</c> (code points).</param>
    private readonly record struct OpenAISchemaSize(int Properties, int Nesting, int EnumValues, int LargeEnumText, int Text)
    {
        public static OpenAISchemaSize Measure(JsonNode schema)
        {
            int nesting = 0, enumValues = 0, largeEnumText = 0, text = 0;
            var definitions = new Queue<JsonNode?>();
            var largest = Walk(schema, 0);
            while (definitions.TryDequeue(out var definition))
            {
                largest = Math.Max(largest, Walk(definition, 0));
            }

            return new(largest, nesting, enumValues, largeEnumText, text);

            int Walk(JsonNode? node, int depth)
            {
                var count = 0;
                switch (node)
                {
                    case JsonObject current:
                        var level = current["properties"] is JsonObject { Count: > 0 } ? depth + 1 : depth;
                        nesting = Math.Max(nesting, level);
                        foreach (var (key, child) in current)
                        {
                            switch (key)
                            {
                                case "properties" when child is JsonObject fields:
                                    count += fields.Count;
                                    foreach (var (name, field) in fields)
                                    {
                                        text += Length(name);
                                        count += Walk(field, level);
                                    }

                                    break;
                                case "$defs" or "definitions" when child is JsonObject named:
                                    foreach (var (name, definition) in named)
                                    {
                                        text += Length(name);
                                        definitions.Enqueue(definition);
                                    }

                                    break;
                                case "enum" when child is JsonArray values:
                                    var length = values.Sum(v => Length(Str(v)));
                                    enumValues += values.Count;
                                    text += length;
                                    if (values.Count > OpenAILargeEnumValues)
                                    {
                                        largeEnumText = Math.Max(largeEnumText, length);
                                    }

                                    break;
                                case "const":
                                    text += Length(Str(child));
                                    break;
                                case "default" or "examples" or "required":
                                    break;
                                default:
                                    count += Walk(child, level);
                                    break;
                            }
                        }

                        break;
                    case JsonArray array:
                        foreach (var item in array)
                        {
                            count += Walk(item, depth);
                        }

                        break;
                }

                return count;
            }
        }

        private static int Length(string? value) => value?.EnumerateRunes().Count() ?? 0;
    }

    private static void ValidateOptions(ToolCatalogPreflightOptions options)
    {
        if (!Enum.IsDefined(options.Profile))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Profile, "Unknown StrictProviderProfile value.");
        }

        if (options.MaxStrictTools is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxStrictTools, "MaxStrictTools must not be negative (0 = no limit).");
        }

        if (options.MaxStrictUnionParameters is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxStrictUnionParameters, "MaxStrictUnionParameters must not be negative (0 = no limit).");
        }

        if (options.MaxStrictOptionalParameters is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxStrictOptionalParameters, "MaxStrictOptionalParameters must not be negative (0 = no limit).");
        }

        if (options.GrammarWeightWarningThreshold is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.GrammarWeightWarningThreshold, "GrammarWeightWarningThreshold must not be negative (0 = off).");
        }
    }

    private static JsonNode? CreateStrictSchema(JsonElement schema, bool isAnthropic)
    {
        if (!isAnthropic)
        {
            return StrictSchema.TryCreate(schema, requireAll: true, removeKeywords: null, allowRecursion: true);
        }

        var created = StrictSchema.TryCreate(schema, requireAll: false, AnthropicUnsupportedKeywords, allowRecursion: false);
        return created is null ? null : NullableEnumsAsAnyOf(created);
    }

    private static JsonNode? TryParseObject(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(schema.GetRawText());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsWriteTool(AIFunctionDeclaration function, string name, HashSet<string> explicitWrites)
    {
        if (explicitWrites.Contains(name))
        {
            return true;
        }

        if (function.GetService(typeof(Toolbox.IToolWriteMetadata)) is Toolbox.IToolWriteMetadata meta)
        {
            return meta.Writes;
        }

        if (function.GetService(typeof(GeneratedAIFunction)) is GeneratedAIFunction generated)
        {
            return generated.Writes;
        }

        return function.GetService(typeof(Execution.JournaledAIFunction)) is not null
            || function is ApprovalRequiredAIFunction
            || function.GetService(typeof(ApprovalRequiredAIFunction)) is not null;
    }

    private static bool IsMarkedPriority(AIFunctionDeclaration function) =>
        function.AdditionalProperties?.TryGetValue(ZiarnoKeys.StrictToolPriority, out var value) == true
        && value switch
        {
            bool flag => flag,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => bool.TryParse(ZiarnoKeys.AsText(value), out var parsed) && parsed,
        };

    private static List<string> NormalizePriority(IReadOnlyList<string>? names)
    {
        var result = new List<string>();
        if (names is null)
        {
            return result;
        }

        foreach (var raw in names)
        {
            if (raw?.Trim() is { Length: > 0 } trimmed && !result.Contains(trimmed, StringComparer.Ordinal))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static bool FitsBudget(int usedUnions, int usedOptional, int addUnions, int addOptional, int maxUnions, int maxOptional) =>
        !((maxUnions > 0 && usedUnions + addUnions > maxUnions)
          || (maxOptional > 0 && usedOptional + addOptional > maxOptional));

    // Mirrors AnthropicRequest.NullableEnumsAsAnyOf; AOT-safe without JsonArray.Add<T>.
    private static JsonNode? NullableEnumsAsAnyOf(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject schema:
                if (schema["type"] is JsonArray types && schema["enum"] is JsonArray values && schema["anyOf"] is null
                    && types.Count == 2 && types.Count(t => Str(t) == "null") == 1
                    && types.FirstOrDefault(t => Str(t) is { } x && x != "null") is { } single)
                {
                    var choices = new JsonArray();
                    foreach (var value in values)
                    {
                        if (value is not null && value.GetValueKind() != JsonValueKind.Null)
                        {
                            choices.AddNode(value.DeepClone());
                        }
                    }

                    schema.Remove("type");
                    schema.Remove("enum");
                    if (choices.Count == 0)
                    {
                        schema["type"] = "null";
                    }
                    else
                    {
                        var typed = new JsonObject { ["type"] = Str(single), ["enum"] = choices };
                        foreach (var (key, keyword) in schema.ToList())
                        {
                            if (key is not ("description" or "title" or "default" or "examples" or "$comment" or "deprecated" or "readOnly" or "writeOnly"))
                            {
                                schema.Remove(key);
                                typed[key] = keyword;
                            }
                        }

                        schema["anyOf"] = new JsonArray().AddNode(typed).AddNode(new JsonObject { ["type"] = "null" });
                    }
                }

                foreach (var (key, child) in schema.ToList())
                {
                    if (key is "properties" or "$defs" or "definitions" or "patternProperties" && child is JsonObject named)
                    {
                        foreach (var (_, subschema) in named.ToList())
                        {
                            NullableEnumsAsAnyOf(subschema);
                        }
                    }
                    else if (key is not ("enum" or "const" or "default" or "examples" or "required"))
                    {
                        NullableEnumsAsAnyOf(child);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    NullableEnumsAsAnyOf(item);
                }

                break;
        }

        return node;
    }

    // Mirrors AnthropicRequest.Complexity.
    private static (int Unions, int Optional) MeasureComplexity(JsonNode? schema)
    {
        var unions = 0;
        var optional = 0;
        Walk(schema);
        return (unions, optional);

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["properties"] is JsonObject properties)
                    {
                        var required = (obj["required"] as JsonArray ?? []).Select(Str).OfType<string>().ToHashSet(StringComparer.Ordinal);
                        foreach (var (name, property) in properties)
                        {
                            if (property is JsonObject p && (p["anyOf"] is JsonArray || p["oneOf"] is JsonArray || p["type"] is JsonArray))
                            {
                                unions++;
                            }

                            if (!required.Contains(name))
                            {
                                optional++;
                            }

                            Walk(property);
                        }
                    }

                    foreach (var (key, child) in obj)
                    {
                        if (key is not ("properties" or "enum" or "const" or "default" or "examples" or "required"))
                        {
                            Walk(child);
                        }
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Walk(item);
                    }

                    break;
            }
        }
    }

    // Mirrors AnthropicStrictGrammar.Properties.
    private static int CountProperties(JsonNode? node)
    {
        var count = 0;
        Walk(node);
        return count;

        void Walk(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var (key, child) in obj)
                    {
                        if (key == "properties" && child is JsonObject properties)
                        {
                            count += properties.Count;
                            foreach (var (_, property) in properties)
                            {
                                Walk(property);
                            }
                        }
                        else if (key is not ("enum" or "const" or "default" or "examples" or "required"))
                        {
                            Walk(child);
                        }
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Walk(item);
                    }

                    break;
            }
        }
    }

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidToolName();

    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidOpenAIToolName();

    [GeneratedRegex(@"\A[a-zA-Z_][a-zA-Z0-9_.:-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidGeminiToolName();

    private sealed record AnalyzedTool(
        AIFunctionDeclaration Function,
        string Name,
        int Index,
        bool Writes,
        bool Priority,
        int ListedIndex,
        bool MarkedPriority,
        bool StrictCompatible,
        int Properties,
        int Unions,
        int Optional,
        int Weight);
}

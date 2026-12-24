using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

/// <summary>
/// Named group of domain tools loaded on demand during a turn (<see cref="OnDemandToolCatalog"/>).
/// Instead of sending a full catalog of 40–200 schemas from the first round, the application groups tools by capability
/// (e.g. "screen", "evidence", "invoices"), and the model opens another group with the discovery tool when needed.
/// </summary>
public sealed partial class ToolGroup
{
    internal const int MaxDescriptionLength = 300;
    private readonly string[] _toolNames;

    public ToolGroup(string key, string description, IEnumerable<string> toolNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!GroupKeyPattern().IsMatch(key))
        {
            throw new ArgumentException(
                $"Tool group key \"{key}\" must have 1–64 ASCII characters [A-Za-z0-9_-] and start with a letter or a digit.",
                nameof(key));
        }

        if (string.Equals(key, OnDemandToolSession.LoadAllKey, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Group key \"{key}\" is reserved for opening the whole authorized catalog.", nameof(key));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        var trimmedDescription = description.Trim();
        if (trimmedDescription.Length > MaxDescriptionLength || HasDisallowedControlChars(trimmedDescription))
        {
            throw new ArgumentException(
                $"The description of tool group \"{key}\" can have up to {MaxDescriptionLength} characters without control characters.",
                nameof(description));
        }

        ArgumentNullException.ThrowIfNull(toolNames);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var name in toolNames)
        {
            if (string.IsNullOrWhiteSpace(name) || !string.Equals(name, name.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException($"Tool group \"{key}\" contains a tool name that is empty or surrounded by whitespace.", nameof(toolNames));
            }

            if (seen.Add(name))
            {
                list.Add(name);
            }
        }

        if (list.Count == 0)
        {
            throw new ArgumentException($"Tool group \"{key}\" must contain at least one tool name.", nameof(toolNames));
        }

        Key = key;
        Description = trimmedDescription;
        _toolNames = [.. list];
    }

    /// <summary>Short group identifier passed in the <c>group</c> argument of the discovery tool.</summary>
    public string Key { get; }

    /// <summary>Concise description of the group's purpose in the instructions for the model.</summary>
    public string Description { get; }

    /// <summary>Unique names of the tools in this group (order preserved).</summary>
    public IReadOnlyList<string> ToolNames => _toolNames;

    internal static bool HasDisallowedControlChars(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsControl(ch) || ch is '\u2028' or '\u2029')
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GroupKeyPattern();
}

/// <summary>Settings of the catalog of tools loaded on demand (<see cref="OnDemandToolCatalog"/>).</summary>
public sealed class OnDemandToolOptions
{
    /// <summary>Default name of the group discovery tool.</summary>
    public const string DefaultDiscoveryToolName = "load_tool_group";

    /// <summary>Name of the tool the model uses to open another group (1–64 characters <c>[A-Za-z0-9_-]</c>).</summary>
    public string DiscoveryToolName { get; init; } = DefaultDiscoveryToolName;

    /// <summary>Optional custom description of the discovery tool (up to 300 characters without control characters).</summary>
    public string? DiscoveryToolDescription { get; init; }

    /// <summary>
    /// Whether the model can pass the value <c>all</c> to open the whole catalog of tools authorized for this turn
    /// (<c>true</c> by default). Never adds tools from outside the list passed to <see cref="OnDemandToolCatalog.CreateSession"/>.
    /// </summary>
    public bool AllowLoadAll { get; init; } = true;

    /// <summary>Keys of the groups available from the first round of the turn (can be overridden in <see cref="OnDemandToolCatalog.CreateSession"/>).</summary>
    public IReadOnlyList<string> InitialGroups { get; init; } = [];

    /// <summary>
    /// Whether authorized tools not assigned to any defined group are visible from the first round
    /// (<c>true</c> by default, a safety margin so that a newly added tool does not silently disappear).
    /// When <c>false</c>, unassigned tools stay hidden until <c>all</c> is called (if <see cref="AllowLoadAll"/> is enabled),
    /// and with <see cref="AllowLoadAll"/> = <c>false</c> they are excluded from the session entirely.
    /// </summary>
    public bool AlwaysIncludeUngrouped { get; init; } = true;
}

/// <summary>Coverage report of the catalog of tools loaded on demand against the application's actual tool set.</summary>
public sealed record OnDemandToolCatalogCoverage
{
    /// <summary>Number of unique functions in the audited tool set (without non-function tools).</summary>
    public int RegisteredToolCount { get; init; }

    /// <summary>Number of audited functions assigned to at least one defined group.</summary>
    public int GroupedToolCount { get; init; }

    /// <summary>Audited functions not assigned to any group of the catalog (in input order).</summary>
    public IReadOnlyList<string> UngroupedTools { get; init; } = [];

    /// <summary>Dead or misspelled tool names listed in catalog groups but absent from the audited set (group key → names).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> UnknownToolsByGroup { get; init; } = ReadOnlyDictionary<string, IReadOnlyList<string>>.Empty;

    /// <summary>Keys of catalog groups that have no tool in the audited set (in registration order).</summary>
    public IReadOnlyList<string> EmptyGroups { get; init; } = [];

    /// <summary>Audited tools that belong to more than one group at once (tool name → group keys).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> OverlappingTools { get; init; } = ReadOnlyDictionary<string, IReadOnlyList<string>>.Empty;

    /// <summary>Whether the catalog covers the tool set exactly: no tools without a group and no unknown names in groups.</summary>
    public bool IsComplete => UngroupedTools.Count == 0 && UnknownToolsByGroup.Count == 0;
}

/// <summary>
/// Definition of tool groups loaded on demand. The catalog itself holds no conversation state and can be
/// shared as a singleton; for each turn it creates a lightweight, thread-safe <see cref="OnDemandToolSession"/>
/// from an already authorized tool list (e.g. from <see cref="Toolbox.For"/>).
/// </summary>
public sealed partial class OnDemandToolCatalog
{
    private readonly ToolGroup[] _groups;
    private readonly Dictionary<string, ToolGroup> _groupsByKey;
    private readonly Dictionary<string, ReadOnlyCollection<string>> _groupsByTool;
    private readonly string[] _initialGroups;

    public OnDemandToolCatalog(IEnumerable<ToolGroup> groups, OnDemandToolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var sourceOptions = options ?? new OnDemandToolOptions();

        if (string.IsNullOrWhiteSpace(sourceOptions.DiscoveryToolName) || !ValidToolNamePattern().IsMatch(sourceOptions.DiscoveryToolName))
        {
            throw new ArgumentException(
                $"Discovery tool name \"{sourceOptions.DiscoveryToolName}\" must have 1–64 ASCII characters [A-Za-z0-9_-].",
                nameof(options));
        }

        string? normalizedDesc = null;
        if (sourceOptions.DiscoveryToolDescription is { } desc)
        {
            var trimmed = desc.Trim();
            if (trimmed.Length > ToolGroup.MaxDescriptionLength || ToolGroup.HasDisallowedControlChars(trimmed))
            {
                throw new ArgumentException(
                    $"The description of the discovery tool can have up to {ToolGroup.MaxDescriptionLength} characters without control characters.",
                    nameof(options));
            }

            normalizedDesc = trimmed.Length > 0 ? trimmed : null;
        }

        var list = new List<ToolGroup>();
        var byKey = new Dictionary<string, ToolGroup>(StringComparer.OrdinalIgnoreCase);
        var groupsByToolBuilder = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group is null)
            {
                throw new ArgumentException("The list of tool groups must not contain a null item.", nameof(groups));
            }

            if (!byKey.TryAdd(group.Key, group))
            {
                throw new ArgumentException($"Duplicate tool group key \"{group.Key}\".", nameof(groups));
            }

            foreach (var toolName in group.ToolNames)
            {
                if (string.Equals(toolName, sourceOptions.DiscoveryToolName, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Group \"{group.Key}\" must not contain the reserved discovery tool name \"{sourceOptions.DiscoveryToolName}\".",
                        nameof(groups));
                }

                if (!groupsByToolBuilder.TryGetValue(toolName, out var ownerGroups))
                {
                    ownerGroups = [];
                    groupsByToolBuilder[toolName] = ownerGroups;
                }

                ownerGroups.Add(group.Key);
            }

            list.Add(group);
        }

        if (sourceOptions.InitialGroups is null)
        {
            throw new ArgumentException("OnDemandToolOptions.InitialGroups must not be null.", nameof(options));
        }

        // Defensive copy of the initial settings: a mutation of the list by the caller does not affect the catalog singleton.
        var initialSnapshot = new List<string>();
        var initialSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var initial in sourceOptions.InitialGroups)
        {
            if (string.IsNullOrWhiteSpace(initial) || !byKey.TryGetValue(initial, out var canonical))
            {
                throw new ArgumentException($"Unknown key of an initial tool group \"{initial}\".", nameof(options));
            }

            if (initialSeen.Add(canonical.Key))
            {
                initialSnapshot.Add(canonical.Key);
            }
        }

        var groupsByTool = new Dictionary<string, ReadOnlyCollection<string>>(groupsByToolBuilder.Count, StringComparer.Ordinal);
        foreach (var (toolName, ownerGroups) in groupsByToolBuilder)
        {
            groupsByTool[toolName] = Array.AsReadOnly(ownerGroups.ToArray());
        }

        _groups = [.. list];
        _groupsByKey = byKey;
        _groupsByTool = groupsByTool;
        _initialGroups = [.. initialSnapshot];
        Options = new OnDemandToolOptions
        {
            DiscoveryToolName = sourceOptions.DiscoveryToolName,
            DiscoveryToolDescription = normalizedDesc,
            AllowLoadAll = sourceOptions.AllowLoadAll,
            InitialGroups = _initialGroups,
            AlwaysIncludeUngrouped = sourceOptions.AlwaysIncludeUngrouped,
        };
    }

    /// <summary>Defined tool groups in registration order.</summary>
    public IReadOnlyList<ToolGroup> Groups => _groups;

    /// <summary>Immutable snapshot of the settings of the on-demand catalog.</summary>
    public OnDemandToolOptions Options { get; }

    /// <summary>Returns the keys of the defined groups that contain the tool named <paramref name="toolName"/> (in registration order).</summary>
    public IReadOnlyList<string> GroupsForTool(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        return _groupsByTool.TryGetValue(toolName, out var groups) ? groups : Array.Empty<string>();
    }

    /// <summary>
    /// Audits the consistency of group definitions against the given tool set: finds functions not assigned to any group,
    /// dead or misspelled tool names in group definitions, groups that are empty for the given set, and tools shared between groups.
    /// Intended among others for guard tests of application catalogs (for all roles and modes).
    /// </summary>
    public OnDemandToolCatalogCoverage AuditCoverage(IEnumerable<AITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var orderedNames = new List<string>();
        var nameSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (tool is null)
            {
                throw new ArgumentException("The list of tools to audit must not contain a null item.", nameof(tools));
            }

            if (tool is not AIFunctionDeclaration decl)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(decl.Name) || !string.Equals(decl.Name, decl.Name.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException("The list of tools to audit contains a function whose name is empty or surrounded by whitespace.", nameof(tools));
            }

            if (string.Equals(decl.Name, Options.DiscoveryToolName, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"The list of tools to audit conflicts with the discovery tool name \"{Options.DiscoveryToolName}\".",
                    nameof(tools));
            }

            if (!nameSet.Add(decl.Name))
            {
                throw new ArgumentException($"Duplicate tool name \"{decl.Name}\" in the list of tools to audit.", nameof(tools));
            }

            orderedNames.Add(decl.Name);
        }

        return AuditCoverageCore(orderedNames, nameSet);
    }

    /// <summary>
    /// Audits the consistency of group definitions against the given list of function names; useful when the application checks
    /// catalog or permission declarations without creating <see cref="AITool"/> instances.
    /// </summary>
    public OnDemandToolCatalogCoverage AuditCoverage(IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        var orderedNames = new List<string>();
        var nameSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in toolNames)
        {
            if (string.IsNullOrWhiteSpace(name) || !string.Equals(name, name.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException("The list of tool names to audit must not contain names that are empty or surrounded by whitespace.", nameof(toolNames));
            }

            if (string.Equals(name, Options.DiscoveryToolName, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"The list of tool names to audit conflicts with the discovery tool name \"{Options.DiscoveryToolName}\".",
                    nameof(toolNames));
            }

            if (!nameSet.Add(name))
            {
                throw new ArgumentException($"Duplicate tool name \"{name}\" in the list of tool names to audit.", nameof(toolNames));
            }

            orderedNames.Add(name);
        }

        return AuditCoverageCore(orderedNames, nameSet);
    }

    private OnDemandToolCatalogCoverage AuditCoverageCore(List<string> orderedNames, HashSet<string> nameSet)
    {
        var ungrouped = new List<string>();
        var overlapping = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var groupedCount = 0;
        for (var i = 0; i < orderedNames.Count; i++)
        {
            var name = orderedNames[i];
            if (_groupsByTool.TryGetValue(name, out var owners))
            {
                groupedCount++;
                if (owners.Count > 1)
                {
                    overlapping[name] = owners;
                }
            }
            else
            {
                ungrouped.Add(name);
            }
        }

        var unknownByGroup = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var emptyGroups = new List<string>();
        for (var i = 0; i < _groups.Length; i++)
        {
            var group = _groups[i];
            var presentCount = 0;
            List<string>? unknown = null;
            for (var j = 0; j < group.ToolNames.Count; j++)
            {
                var toolName = group.ToolNames[j];
                if (nameSet.Contains(toolName))
                {
                    presentCount++;
                }
                else
                {
                    (unknown ??= []).Add(toolName);
                }
            }

            if (unknown is not null)
            {
                unknownByGroup[group.Key] = Array.AsReadOnly(unknown.ToArray());
            }

            if (presentCount == 0)
            {
                emptyGroups.Add(group.Key);
            }
        }

        return new OnDemandToolCatalogCoverage
        {
            RegisteredToolCount = orderedNames.Count,
            GroupedToolCount = groupedCount,
            UngroupedTools = ungrouped.Count == 0 ? Array.Empty<string>() : Array.AsReadOnly(ungrouped.ToArray()),
            UnknownToolsByGroup = unknownByGroup.Count == 0
                ? ReadOnlyDictionary<string, IReadOnlyList<string>>.Empty
                : new ReadOnlyDictionary<string, IReadOnlyList<string>>(unknownByGroup),
            EmptyGroups = emptyGroups.Count == 0 ? Array.Empty<string>() : Array.AsReadOnly(emptyGroups.ToArray()),
            OverlappingTools = overlapping.Count == 0
                ? ReadOnlyDictionary<string, IReadOnlyList<string>>.Empty
                : new ReadOnlyDictionary<string, IReadOnlyList<string>>(overlapping),
        };
    }

    /// <summary>
    /// Creates a session for one turn from an already authorized tool list (e.g. from <see cref="Toolbox.For"/>).
    /// Groups without a single authorized tool (e.g. writing-only ones in <see cref="ToolWriteMode.ReadOnly"/> mode)
    /// are completely hidden from the model.
    /// </summary>
    public OnDemandToolSession CreateSession(IEnumerable<AITool> authorizedTools, IEnumerable<string>? initialGroups = null)
    {
        ArgumentNullException.ThrowIfNull(authorizedTools);

        var effectiveInitial = initialGroups is null ? _initialGroups : ValidateInitialGroups(initialGroups);
        var prepared = PrepareAuthorizedTools(authorizedTools);

        var initialLoaded = new List<string>();
        var initialSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requested in effectiveInitial)
        {
            if (_groupsByKey.TryGetValue(requested, out var canonical)
                && prepared.AvailableByKey.ContainsKey(canonical.Key)
                && initialSet.Add(canonical.Key))
            {
                initialLoaded.Add(canonical.Key);
            }
        }

        return new OnDemandToolSession(
            Options,
            prepared.ReachableTools,
            prepared.ReachableNames,
            prepared.AvailableGroups,
            prepared.AvailableByKey,
            prepared.ReachableUngrouped,
            initialLoaded,
            forceFull: false);
    }

    /// <summary>
    /// Creates a session for one turn with the full reachable authorized tool catalog open from the start
    /// (<see cref="OnDemandToolSession.IsFiltered"/> = <c>false</c>, <see cref="OnDemandToolSession.AllLoaded"/> = <c>true</c>,
    /// without the discovery tool and without appending discovery instructions). Keeps the reachability rules
    /// (<see cref="OnDemandToolOptions.AlwaysIncludeUngrouped"/> and <see cref="OnDemandToolOptions.AllowLoadAll"/>)
    /// and the full validation of the <paramref name="authorizedTools"/> list.
    /// </summary>
    public OnDemandToolSession CreateFullSession(IEnumerable<AITool> authorizedTools)
    {
        ArgumentNullException.ThrowIfNull(authorizedTools);

        var prepared = PrepareAuthorizedTools(authorizedTools);
        var allLoaded = new List<string>(prepared.AvailableGroups.Count);
        foreach (var group in prepared.AvailableGroups)
        {
            allLoaded.Add(group.Key);
        }

        return new OnDemandToolSession(
            Options,
            prepared.ReachableTools,
            prepared.ReachableNames,
            prepared.AvailableGroups,
            prepared.AvailableByKey,
            prepared.ReachableUngrouped,
            allLoaded,
            forceFull: true);
    }

    private PreparedCatalog PrepareAuthorizedTools(IEnumerable<AITool> authorizedTools)
    {
        var rawTools = new List<AITool>();
        var rawAuthorizedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in authorizedTools)
        {
            if (tool is null)
            {
                throw new ArgumentException("The list of authorized tools must not contain a null item.", nameof(authorizedTools));
            }

            if (tool is AIFunctionDeclaration decl)
            {
                if (string.Equals(decl.Name, Options.DiscoveryToolName, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"The list of authorized tools conflicts with the discovery tool name \"{Options.DiscoveryToolName}\".",
                        nameof(authorizedTools));
                }

                if (!rawAuthorizedNames.Add(decl.Name))
                {
                    throw new ArgumentException(
                        $"Duplicate tool name \"{decl.Name}\" in the list of authorized tools.",
                        nameof(authorizedTools));
                }
            }

            rawTools.Add(tool);
        }

        var availableGroups = new List<ToolGroup>();
        var availableByKey = new Dictionary<string, ToolGroup>(StringComparer.OrdinalIgnoreCase);
        var inAvailableGroup = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _groups)
        {
            var present = group.ToolNames.Where(rawAuthorizedNames.Contains).ToArray();
            if (present.Length == 0)
            {
                continue;
            }

            var filtered = new ToolGroup(group.Key, group.Description, present);
            availableGroups.Add(filtered);
            availableByKey[filtered.Key] = filtered;
            foreach (var name in present)
            {
                inAvailableGroup.Add(name);
            }
        }

        var includeUngroupedEver = Options.AlwaysIncludeUngrouped || Options.AllowLoadAll;
        var reachableTools = new List<AITool>(rawTools.Count);
        var reachableNames = new HashSet<string>(StringComparer.Ordinal);
        var reachableUngrouped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in rawTools)
        {
            if (tool is not AIFunctionDeclaration decl)
            {
                reachableTools.Add(tool);
                continue;
            }

            var isUngrouped = !_groupsByTool.ContainsKey(decl.Name);
            if (isUngrouped && !includeUngroupedEver)
            {
                // With AlwaysIncludeUngrouped=false and AllowLoadAll=false, unassigned tools can never be used.
                continue;
            }

            if (!isUngrouped && !inAvailableGroup.Contains(decl.Name))
            {
                continue;
            }

            reachableTools.Add(tool);
            reachableNames.Add(decl.Name);
            if (isUngrouped)
            {
                reachableUngrouped.Add(decl.Name);
            }
        }

        return new PreparedCatalog(reachableTools, reachableNames, availableGroups, availableByKey, reachableUngrouped);
    }

    private readonly record struct PreparedCatalog(
        List<AITool> ReachableTools,
        HashSet<string> ReachableNames,
        List<ToolGroup> AvailableGroups,
        Dictionary<string, ToolGroup> AvailableByKey,
        HashSet<string> ReachableUngrouped);

    private string[] ValidateInitialGroups(IEnumerable<string> initialGroups)
    {
        var list = new List<string>();
        foreach (var key in initialGroups)
        {
            if (string.IsNullOrWhiteSpace(key) || !_groupsByKey.TryGetValue(key, out var canonical))
            {
                throw new ArgumentException($"Unknown key of an initial tool group \"{key}\".", nameof(initialGroups));
            }

            list.Add(canonical.Key);
        }

        return [.. list];
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidToolNamePattern();
}

/// <summary>
/// Thread-safe loading state of tool groups for one turn (or conversation), created by
/// <see cref="OnDemandToolCatalog.CreateSession"/>. Works directly with the Ziarno tool loop
/// (<see cref="ToolLoopChatClient"/> and <see cref="ToolRoundChatClient"/>), with and without streaming, and
/// keeps all <see cref="Toolbox"/> safeguards (write modes, data guard, audit, limits).
/// </summary>
public sealed class OnDemandToolSession
{
    internal const string OptionKey = "ziarno.on_demand_tools";
    internal const string SuppressPreselectionOptionKey = "ziarno.on_demand_tools.suppress_preselection";
    internal const string LoadAllKey = "all";

    /// <summary>
    /// Marker in <see cref="AIContent.AdditionalProperties"/> of a <see cref="FunctionResultContent"/> result, set by
    /// the Ziarno tool loop when a call to a tool from an unloaded group was rejected without execution.
    /// </summary>
    public const string UnloadedToolRefusalKey = "ziarno.on_demand_tools.rejected_unloaded";

    // Both variants are parsed back by TryExtractRejectedUnloadedToolName, whatever the current language is.
    private static readonly (string Prefix, string Middle, string Suffix) EnglishRefusal =
        ("Tool \"", "\" is not loaded in this turn yet; first call ", " to make the right tool set available.");

    private static readonly (string Prefix, string Middle, string Suffix) PolishRefusal =
        ("Narzędzie „", "” nie jest jeszcze załadowane w tej turze — wywołaj najpierw ", ", aby udostępnić właściwy zestaw narzędzi.");

    private const int MaxEchoedTokenLength = 64;
    private static readonly AsyncLocal<int> PreselectionSuppressionDepth = new();

    private readonly OnDemandToolOptions _options;
    private readonly List<AITool> _authorizedTools;
    private readonly HashSet<string> _authorizedNames;
    private readonly ToolGroup[] _availableGroups;
    private readonly Dictionary<string, ToolGroup> _availableByKey;
    private readonly HashSet<string> _ungroupedNames;
    private readonly Lock _sync = new();
    private readonly List<string> _loadedGroups;
    private readonly HashSet<string> _loadedGroupSet;
    private readonly HashSet<string> _offeredNames;
    private readonly OnDemandDiscoveryFunction? _discoveryTool;
    private bool _allLoaded;

    internal OnDemandToolSession(
        OnDemandToolOptions options,
        List<AITool> authorizedTools,
        HashSet<string> authorizedNames,
        List<ToolGroup> availableGroups,
        Dictionary<string, ToolGroup> availableByKey,
        HashSet<string> ungroupedNames,
        List<string> initialLoaded,
        bool forceFull = false)
    {
        _options = options;
        _authorizedTools = authorizedTools;
        _authorizedNames = authorizedNames;
        _availableGroups = [.. availableGroups];
        _availableByKey = availableByKey;
        _ungroupedNames = ungroupedNames;
        _loadedGroups = [.. initialLoaded];
        _loadedGroupSet = new HashSet<string>(initialLoaded, StringComparer.Ordinal);
        _offeredNames = new HashSet<string>(StringComparer.Ordinal);

        if (forceFull)
        {
            foreach (var name in _authorizedNames)
            {
                _offeredNames.Add(name);
            }
        }
        else
        {
            if (_options.AlwaysIncludeUngrouped)
            {
                foreach (var name in _ungroupedNames)
                {
                    _offeredNames.Add(name);
                }
            }

            foreach (var key in _loadedGroups)
            {
                foreach (var name in _availableByKey[key].ToolNames)
                {
                    _offeredNames.Add(name);
                }
            }
        }

        // Whether there is at least one reachable authorized tool that can be loaded later.
        var hasLoadableUnloadedGroup = !forceFull && _availableGroups.Any(g => !_loadedGroupSet.Contains(g.Key) && g.ToolNames.Any(n => !_offeredNames.Contains(n)));
        var hasLoadableUngroupedViaAll = !forceFull && _options.AllowLoadAll && !_options.AlwaysIncludeUngrouped && _ungroupedNames.Count > 0;
        IsFiltered = hasLoadableUnloadedGroup || hasLoadableUngroupedViaAll;
        _allLoaded = !IsFiltered;

        if (IsFiltered)
        {
            var enumValues = new List<string>(_availableGroups.Length + (_options.AllowLoadAll ? 1 : 0));
            foreach (var group in _availableGroups)
            {
                enumValues.Add(group.Key);
            }

            if (_options.AllowLoadAll)
            {
                enumValues.Add(LoadAllKey);
            }

            var description = string.IsNullOrWhiteSpace(_options.DiscoveryToolDescription)
                ? BuildDefaultDiscoveryDescription(_options.AllowLoadAll)
                : _options.DiscoveryToolDescription.Trim();
            _discoveryTool = new OnDemandDiscoveryFunction(this, _options.DiscoveryToolName, description, enumValues);
        }
    }

    /// <summary>Name of the group discovery tool configured in the catalog.</summary>
    public string DiscoveryToolName => _options.DiscoveryToolName;

    /// <summary>Authorized groups available in this session (only those with a non-empty set of authorized tools).</summary>
    public IReadOnlyList<ToolGroup> AvailableGroups => _availableGroups;

    /// <summary>Whether the catalog in this session is narrowed at the start (there are unloaded groups that can be opened).</summary>
    public bool IsFiltered { get; }

    /// <summary>Group discovery tool (<c>null</c> when all reachable authorized tools are available from the start).</summary>
    public AIFunction? DiscoveryTool => _discoveryTool;

    /// <summary>Total number of reachable authorized functions in this session (without the discovery tool).</summary>
    public int AuthorizedToolCount => _authorizedNames.Count;

    /// <summary>Number of authorized functions currently offered to the model (without the discovery tool).</summary>
    public int OfferedToolCount
    {
        get
        {
            lock (_sync)
            {
                return _offeredNames.Count;
            }
        }
    }

    /// <summary>Whether the whole reachable authorized catalog of the session is open (e.g. by calling <c>all</c> or after opening all groups).</summary>
    public bool AllLoaded
    {
        get
        {
            lock (_sync)
            {
                return _allLoaded;
            }
        }
    }

    /// <summary>Snapshot of the keys of groups loaded so far in this session (in loading order).</summary>
    public IReadOnlyList<string> LoadedGroups
    {
        get
        {
            lock (_sync)
            {
                return [.. _loadedGroups];
            }
        }
    }

    /// <summary>
    /// Full list of the session's reachable tools (all reachable authorized tools and optionally <see cref="DiscoveryTool"/>).
    /// The Ziarno round layer narrows it to <see cref="OfferedTools"/> in every round.
    /// </summary>
    public IList<AITool> AllTools =>
        _discoveryTool is null ? [.. _authorizedTools] : [.. _authorizedTools, _discoveryTool];

    internal IReadOnlyList<AITool> AuthorizedToolsInternal => _authorizedTools;

    /// <summary>
    /// Returns the list of tools to send to the model in the current round: the currently loaded groups, any unassigned
    /// tools, tools already present in the conversation history (required for history consistency at providers and for resuming
    /// <see cref="ToolWriteMode.Suggest"/> approvals), the tool required by <paramref name="toolMode"/>, non-function tools
    /// (e.g. web search) and <see cref="DiscoveryTool"/> (until the catalog is fully open, or when the discovery
    /// tool has already appeared in the history).
    /// </summary>
    public IList<AITool> OfferedTools(IEnumerable<ChatMessage>? history = null, ChatToolMode? toolMode = null) =>
        OfferedToolsCore(history, toolMode, extraNonFunctionTools: null);

    internal IList<AITool> OfferedToolsCore(
        IEnumerable<ChatMessage>? history,
        ChatToolMode? toolMode,
        IReadOnlyList<AITool>? extraNonFunctionTools)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        bool allLoaded;
        lock (_sync)
        {
            allLoaded = _allLoaded;
            foreach (var name in _offeredNames)
            {
                keep.Add(name);
            }
        }

        var discoverySeenInHistory = false;
        if (history is not null)
        {
            var list = history as IReadOnlyList<ChatMessage> ?? [.. history];
            var results = ToolCallResults.Match(list);
            foreach (var content in list.SelectMany(m => m.Contents))
            {
                var name = content switch
                {
                    FunctionCallContent call => HasRefusalMark(call.AdditionalProperties) || IsRejectedUnloadedResult(results.GetValueOrDefault(call)) ? null : call.Name,
                    ToolApprovalRequestContent { ToolCall: FunctionCallContent call } => call.Name,
                    ToolApprovalResponseContent { ToolCall: FunctionCallContent call } => call.Name,
                    _ => null,
                };
                if (name is not null)
                {
                    AddHistoryTool(name, keep, ref discoverySeenInHistory);
                }
            }
        }

        if (toolMode is RequiredChatToolMode { RequiredFunctionName: { } required })
        {
            if (_authorizedNames.Contains(required))
            {
                keep.Add(required);
            }
            else if (_discoveryTool is not null && string.Equals(required, _discoveryTool.Name, StringComparison.Ordinal))
            {
                discoverySeenInHistory = true;
            }
        }

        var extraCount = extraNonFunctionTools?.Count ?? 0;
        var result = new List<AITool>(_authorizedTools.Count + extraCount + (_discoveryTool is not null ? 1 : 0));
        foreach (var tool in _authorizedTools)
        {
            if (tool is not AIFunctionDeclaration decl || keep.Contains(decl.Name))
            {
                result.Add(tool);
            }
        }

        if (extraNonFunctionTools is { Count: > 0 })
        {
            for (var i = 0; i < extraNonFunctionTools.Count; i++)
            {
                var extra = extraNonFunctionTools[i];
                if (!result.Contains(extra))
                {
                    result.Add(extra);
                }
            }
        }

        // The discovery tool stays in the definitions when there are still unopened tools OR when it was already called in the history
        // (Anthropic rejects a history with a tool_use whose tool has no definition in the tools array).
        if (_discoveryTool is not null && (!allLoaded || discoverySeenInHistory))
        {
            result.Add(_discoveryTool);
        }

        return result;
    }

    /// <summary>
    /// Tries to open the given tool group (or <c>all</c>, if <see cref="OnDemandToolOptions.AllowLoadAll"/> is enabled).
    /// Unknown or unauthorized keys are rejected (fail-closed). The operation is thread-safe and idempotent.
    /// </summary>
    public bool TryLoadGroup(string? groupKey, out string message)
    {
        if (string.IsNullOrWhiteSpace(groupKey))
        {
            message = FormatInvalidGroupMessage(ZiarnoTexts.Polish ? "(pusty)" : "(empty)");
            return false;
        }

        var key = groupKey.Trim();
        lock (_sync)
        {
            if (string.Equals(key, LoadAllKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!_options.AllowLoadAll)
                {
                    message = FormatInvalidGroupMessage(key);
                    return false;
                }

                var alreadyAll = _allLoaded;
                _allLoaded = true;
                foreach (var name in _authorizedNames)
                {
                    _offeredNames.Add(name);
                }

                foreach (var group in _availableGroups)
                {
                    if (_loadedGroupSet.Add(group.Key))
                    {
                        _loadedGroups.Add(group.Key);
                    }
                }

                message = alreadyAll
                    ? (ZiarnoTexts.Polish
                        ? $"Pełny autoryzowany katalog narzędzi ({_authorizedNames.Count}) był już otwarty."
                        : $"The full authorized tool catalog ({_authorizedNames.Count}) was already open.")
                    : (ZiarnoTexts.Polish
                        ? $"Udostępniono pełny autoryzowany katalog narzędzi ({_authorizedNames.Count}). Możesz teraz wywołać potrzebne narzędzia."
                        : $"The full authorized tool catalog ({_authorizedNames.Count}) is now available. You can now call the tools you need.");
                return true;
            }

            if (!_availableByKey.TryGetValue(key, out var found))
            {
                message = FormatInvalidGroupMessage(key);
                return false;
            }

            var added = _loadedGroupSet.Add(found.Key);
            if (added)
            {
                _loadedGroups.Add(found.Key);
            }

            foreach (var name in found.ToolNames)
            {
                _offeredNames.Add(name);
            }

            if (_offeredNames.Count >= _authorizedNames.Count)
            {
                _allLoaded = true;
            }

            var toolList = string.Join(", ", found.ToolNames);
            message = added
                ? (ZiarnoTexts.Polish
                    ? $"Udostępniono zestaw narzędzi „{found.Key}”: {toolList}."
                    : $"Tool set \"{found.Key}\" is now available: {toolList}.")
                : (ZiarnoTexts.Polish
                    ? $"Zestaw narzędzi „{found.Key}” był już dostępny: {toolList}."
                    : $"Tool set \"{found.Key}\" was already available: {toolList}.");
            return true;
        }
    }

    /// <summary>
    /// Builds a concise instruction block with the list of available groups for the model. Returns an empty string when the session does not narrow the catalog.
    /// </summary>
    public string BuildInstructions(string? header = null)
    {
        if (!IsFiltered)
        {
            return "";
        }

        var sb = new StringBuilder(256);
        if (!string.IsNullOrWhiteSpace(header))
        {
            sb.AppendLine(header.Trim());
        }
        else
        {
            sb.Append((ZiarnoTexts.Polish
                ? "Jeśli brakuje potrzebnego narzędzia, wywołaj "
                : "If a tool you need is missing, call "))
                .Append(_options.DiscoveryToolName)
                .Append('.');
            if (_options.AllowLoadAll)
            {
                sb.Append((ZiarnoTexts.Polish ? " Wartość \"" : " The value \""))
                    .Append(LoadAllKey)
                    .Append((ZiarnoTexts.Polish
                        ? "\" otwiera cały autoryzowany katalog narzędzi dla tej tury."
                        : "\" opens the whole authorized tool catalog for this turn."));
            }

            sb.AppendLine();
        }

        if (_availableGroups.Length > 0)
        {
            sb.AppendLine((ZiarnoTexts.Polish ? "Dostępne zestawy narzędzi:" : "Available tool sets:"));
            foreach (var group in _availableGroups)
            {
                sb.Append("- ").Append(group.Key).Append(" – ").AppendLine(group.Description);
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Returns cloned <see cref="ChatOptions"/> with the session catalog attached, the session marker for the Ziarno loop
    /// and, optionally, the list of available sets appended to <see cref="ChatOptions.Instructions"/>. Keeps the non-function
    /// tools (e.g. web search) present in <paramref name="options"/> and never modifies the passed object. Options from an earlier session
    /// may be passed again: its list of sets is removed from the instructions.
    /// </summary>
    public ChatOptions Apply(ChatOptions? options = null, bool appendInstructions = true)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        var extraNonFunctions = ExtractExtraNonFunctionTools(options?.Tools);
        var baseTools = IsFiltered ? AllTools : OfferedTools();
        if (extraNonFunctions.Count > 0)
        {
            foreach (var extra in extraNonFunctions)
            {
                if (!baseTools.Contains(extra))
                {
                    baseTools.Add(extra);
                }
            }
        }

        copy.Tools = baseTools;
        // Otherwise the model would still read about sets that this session does not have, for example after a change to ReadOnly.
        if (copy.AdditionalProperties?.GetValueOrDefault(OptionKey) is OnDemandToolSession earlier && earlier != this
            && copy.Instructions is { } instructions && earlier.BuildInstructions() is { Length: > 0 } old
            && instructions.IndexOf(old, StringComparison.Ordinal) is var at and >= 0)
        {
            var rest = instructions[..at].TrimEnd() + instructions[(at + old.Length)..];
            copy.Instructions = string.IsNullOrWhiteSpace(rest) ? null : rest;
        }

        if (IsFiltered)
        {
            var props = copy.AdditionalProperties ??= [];
            props[OptionKey] = this;
            props.Remove(SuppressPreselectionOptionKey);
            if (appendInstructions)
            {
                var block = BuildInstructions();
                if (block.Length > 0)
                {
                    if (string.IsNullOrWhiteSpace(copy.Instructions))
                    {
                        copy.Instructions = block;
                    }
                    else if (!copy.Instructions.Contains(block, StringComparison.Ordinal))
                    {
                        copy.Instructions = copy.Instructions.TrimEnd() + "\n\n" + block;
                    }
                }
            }
        }
        else
        {
            // Always remove a possible old narrowed session from the cloned options of the previous turn (fail-closed when the mode changes, e.g. to ReadOnly),
            // and signal the Ziarno pipeline that the global IToolSelector must not narrow the tools or query the model again for a full session.
            var props = copy.AdditionalProperties ??= [];
            props.Remove(OptionKey);
            props[SuppressPreselectionOptionKey] = true;
        }

        return copy;
    }

    internal List<AITool> ExtractExtraNonFunctionTools(IList<AITool>? callerTools)
    {
        var extras = new List<AITool>();
        if (callerTools is null)
        {
            return extras;
        }

        for (var i = 0; i < callerTools.Count; i++)
        {
            var tool = callerTools[i];
            if (tool is not null and not AIFunctionDeclaration && !_authorizedTools.Contains(tool) && !extras.Contains(tool))
            {
                extras.Add(tool);
            }
        }

        return extras;
    }

    internal static OnDemandToolSession? From(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(OptionKey, out var value) == true ? value as OnDemandToolSession : null;

    internal static bool ShouldSuppressPreselection(ChatOptions? options) =>
        From(options) is not null
        || (options?.AdditionalProperties?.TryGetValue(SuppressPreselectionOptionKey, out var flag) == true && flag is true);

    internal static bool IsPreselectionSuppressed => PreselectionSuppressionDepth.Value > 0;

    internal static IDisposable SuppressPreselection()
    {
        var previous = PreselectionSuppressionDepth.Value;
        PreselectionSuppressionDepth.Value = previous + 1;
        return new PreselectionSuppressionScope(previous);
    }

    internal static bool HasDiscoveryTool(IList<AITool>? tools)
    {
        if (tools is null)
        {
            return false;
        }

        for (var i = 0; i < tools.Count; i++)
        {
            if (IsDiscoveryTool(tools[i]))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsDiscoveryTool(AITool tool) =>
        tool is AIFunction fn && fn.GetService(typeof(DiscoveryMarker)) is not null;

    internal static bool IsUnloadedToolGuard(AITool tool) =>
        tool is AIFunction fn && fn.GetService(typeof(UnloadedToolGuardMarker)) is not null;

    internal AIFunction CreateUnloadedGuardFunction(string toolName) =>
        new UnloadedToolGuardFunction(toolName, _options.DiscoveryToolName);

    internal static string FormatUnloadedToolRefusal(string toolName, string discoveryToolName)
    {
        var (prefix, middle, suffix) = ZiarnoTexts.Polish ? PolishRefusal : EnglishRefusal;
        return $"{prefix}{toolName}{middle}{discoveryToolName}{suffix}";
    }

    /// <summary>
    /// Whether <paramref name="result"/> comes from rejecting an attempt to call a tool from an unloaded group,
    /// recognized both by the <see cref="UnloadedToolRefusalKey"/> marker (also after JSON serialization)
    /// and by the guard's standard refusal message.
    /// </summary>
    public static bool IsRejectedUnloadedResult(FunctionResultContent? result)
    {
        if (result is null)
        {
            return false;
        }

        return HasRefusalMark(result.AdditionalProperties) || TryExtractRejectedUnloadedToolName(result, out _);
    }

    /// <summary>On the result of a refused call, or on the call itself when it stays without a result.</summary>
    private static bool HasRefusalMark(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(UnloadedToolRefusalKey, out var flag) == true && flag is true or JsonElement { ValueKind: JsonValueKind.True };

    internal bool IsAuthorized(string toolName) => _authorizedNames.Contains(toolName);

    /// <summary>Tries to read the name of the rejected unloaded tool from the guard's standard message.</summary>
    public static bool TryExtractRejectedUnloadedToolName(FunctionResultContent? result, out string toolName)
    {
        toolName = "";
        if (result?.Result is null)
        {
            return false;
        }

        var text = result.Result switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
            _ => null,
        };
        return !string.IsNullOrEmpty(text)
            && (TryExtract(text, EnglishRefusal, out toolName) || TryExtract(text, PolishRefusal, out toolName));
    }

    private static bool TryExtract(string text, (string Prefix, string Middle, string Suffix) refusal, out string toolName)
    {
        toolName = "";
        if (!text.StartsWith(refusal.Prefix, StringComparison.Ordinal) || !text.EndsWith(refusal.Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var middleIdx = text.IndexOf(refusal.Middle, refusal.Prefix.Length, StringComparison.Ordinal);
        if (middleIdx <= refusal.Prefix.Length)
        {
            return false;
        }

        var extracted = text.Substring(refusal.Prefix.Length, middleIdx - refusal.Prefix.Length).Trim();
        if (extracted.Length == 0)
        {
            return false;
        }

        toolName = extracted;
        return true;
    }

    private void AddHistoryTool(string name, HashSet<string> keep, ref bool discoverySeenInHistory)
    {
        if (_authorizedNames.Contains(name))
        {
            keep.Add(name);
        }
        else if (_discoveryTool is not null && string.Equals(name, _discoveryTool.Name, StringComparison.Ordinal))
        {
            discoverySeenInHistory = true;
        }
    }

    private string FormatInvalidGroupMessage(string invalidKey)
    {
        var choices = new List<string>(_availableGroups.Length + (_options.AllowLoadAll ? 1 : 0));
        foreach (var group in _availableGroups)
        {
            choices.Add(group.Key);
        }

        if (_options.AllowLoadAll)
        {
            choices.Add(LoadAllKey);
        }

        return (ZiarnoTexts.Polish
                ? string.Create(CultureInfo.InvariantCulture, $"Nieznany lub niedostępny zestaw narzędzi „{SanitizeEcho(invalidKey)}”. Dostępne wartości parametru group: {string.Join(", ", choices)}.")
                : string.Create(CultureInfo.InvariantCulture, $"Unknown or unavailable tool set \"{SanitizeEcho(invalidKey)}\". Available values of the group parameter: {string.Join(", ", choices)}."));
    }

    internal static string SanitizeEcho(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return ZiarnoTexts.Polish ? "(pusty)" : "(empty)";
        }

        var sb = new StringBuilder(Math.Min(raw.Length, MaxEchoedTokenLength + 1));
        for (var i = 0; i < raw.Length && sb.Length < MaxEchoedTokenLength; i++)
        {
            var ch = raw[i];
            sb.Append(char.IsControl(ch) || ch is '\u2028' or '\u2029' ? ' ' : ch);
        }

        if (raw.Length > MaxEchoedTokenLength)
        {
            sb.Append('…');
        }

        return sb.ToString();
    }

    private static string BuildDefaultDiscoveryDescription(bool allowLoadAll) =>
        allowLoadAll
            ? (ZiarnoTexts.Polish
                ? "Udostępnia dodatkowy zestaw narzędzi w tej turze. Przekaż klucz zestawu albo \"all\", aby otworzyć cały autoryzowany katalog."
                : "Makes an additional tool set available in this turn. Pass the key of a set, or \"all\" to open the whole authorized catalog.")
            : (ZiarnoTexts.Polish
                ? "Udostępnia dodatkowy zestaw narzędzi w tej turze. Przekaż klucz jednego z dostępnych zestawów."
                : "Makes an additional tool set available in this turn. Pass the key of one of the available sets.");

    private sealed class PreselectionSuppressionScope(int previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                PreselectionSuppressionDepth.Value = previous;
            }
        }
    }

    /// <summary>Internal marker detected by <see cref="ToolPreselectionChatClient"/> and <see cref="ToolLoopChatClient"/>.</summary>
    internal sealed class DiscoveryMarker;

    /// <summary>Internal marker of the substitute guard function, which needs no approval, for tools from unloaded groups.</summary>
    internal sealed class UnloadedToolGuardMarker;

    /// <summary>
    /// Lightweight guard function used only inside the execution loop (never sent to the provider) in
    /// <see cref="ToolErrorMode.Model"/> mode: it replaces unloaded tools (also <see cref="ApprovalRequiredAIFunction"/>
    /// in <see cref="ToolWriteMode.Suggest"/> mode), so that a call attempted before the group is loaded neither runs
    /// the tool nor issues an approval request, but returns to the model an instruction to use the discovery tool.
    /// </summary>
    private sealed class UnloadedToolGuardFunction(string name, string discoveryToolName) : AIFunction
    {
        private static readonly UnloadedToolGuardMarker Marker = new();
        private static readonly JsonElement OpenSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

        public override string Name => name;
        public override string Description => "";
        public override JsonElement JsonSchema => OpenSchema;

        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(UnloadedToolGuardMarker) ? Marker : base.GetService(serviceType, serviceKey);

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>(FormatUnloadedToolRefusal(name, discoveryToolName));
    }

    /// <summary>
    /// Group loading tool that is fully compatible with Native AOT (no JSON reflection) and with the strict mode of OpenAI/Anthropic.
    /// </summary>
    private sealed class OnDemandDiscoveryFunction : AIFunction
    {
        private static readonly DiscoveryMarker Marker = new();
        private readonly OnDemandToolSession _session;
        private readonly string _name;
        private readonly string _description;
        private readonly JsonElement _schema;

        public OnDemandDiscoveryFunction(OnDemandToolSession session, string name, string description, IReadOnlyList<string> enumValues)
        {
            _session = session;
            _name = name;
            _description = description;
            _schema = BuildSchema(enumValues);
        }

        public override string Name => _name;
        public override string Description => _description;
        public override JsonElement JsonSchema => _schema;

        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(DiscoveryMarker) ? Marker : base.GetService(serviceType, serviceKey);

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arguments is null || arguments.Count == 0)
            {
                return ValueTask.FromResult<object?>(_session.FormatInvalidGroupMessage(ZiarnoTexts.Polish ? "(brak)" : "(none)"));
            }

            foreach (var key in arguments.Keys)
            {
                if (!string.Equals(key, "group", StringComparison.Ordinal))
                {
                    return ValueTask.FromResult<object?>(
                        (ZiarnoTexts.Polish
                            ? $"Narzędzie {_name} przyjmuje wyłącznie parametr „group” (otrzymano nieznany parametr „{SanitizeEcho(key)}”)."
                            : $"Tool {_name} accepts only the \"group\" parameter (received unknown parameter \"{SanitizeEcho(key)}\")."));
                }
            }

            if (!arguments.TryGetValue("group", out var raw) || raw is null)
            {
                return ValueTask.FromResult<object?>(_session.FormatInvalidGroupMessage(ZiarnoTexts.Polish ? "(brak)" : "(none)"));
            }

            var groupKey = raw switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
                JsonValue val when val.TryGetValue<string>(out var str) => str,
                _ => null,
            };
            if (groupKey is null)
            {
                return ValueTask.FromResult<object?>((ZiarnoTexts.Polish
                    ? $"Parametr „group” w narzędziu {_name} musi być tekstem."
                    : $"The \"group\" parameter of tool {_name} must be text."));
            }

            _ = _session.TryLoadGroup(groupKey, out var response);
            return ValueTask.FromResult<object?>(response);
        }

        private static JsonElement BuildSchema(IReadOnlyList<string> enumValues)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("type", "object");
                writer.WriteStartObject("properties");
                writer.WriteStartObject("group");
                writer.WriteString("type", "string");
                writer.WriteString("description", (ZiarnoTexts.Polish
                    ? "Klucz zestawu narzędzi do udostępnienia."
                    : "Key of the tool set to make available."));
                writer.WriteStartArray("enum");
                foreach (var value in enumValues)
                {
                    writer.WriteStringValue(value);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteStartArray("required");
                writer.WriteStringValue("group");
                writer.WriteEndArray();
                writer.WriteBoolean("additionalProperties", false);
                writer.WriteEndObject();
            }

            using var doc = JsonDocument.Parse(buffer.ToArray());
            return doc.RootElement.Clone();
        }
    }
}

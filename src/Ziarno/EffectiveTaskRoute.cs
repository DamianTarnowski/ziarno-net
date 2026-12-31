using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Effective settings of one candidate in a task route after merging task, model and provider settings. Contains metadata only
/// (no secrets, no endpoint addresses with tokens and no prompt content).
/// </summary>
public sealed record EffectiveModelRoute
{
    public required string ModelAlias { get; init; }

    public required string Provider { get; init; }

    public required string ProviderType { get; init; }

    public required string ModelId { get; init; }

    public bool Local { get; init; }

    public string? Residency { get; init; }

    public bool HasPricing { get; init; }

    public string? PricingCurrency { get; init; }

    public ModelState State { get; init; }

    public int RequestTimeoutSeconds { get; init; }

    public int HeadersTimeoutSeconds { get; init; }

    public int StreamIdleTimeoutSeconds { get; init; }

    public bool? StrictTools { get; init; }

    /// <summary>Effective reasoning level after raising it to <see cref="MinReasoning"/> (as in <c>ModelDefaultsChatClient</c>).</summary>
    public ReasoningEffort? Reasoning { get; init; }

    public ReasoningEffort? MinReasoning { get; init; }

    public string? Effort { get; init; }

    public string? MinEffort { get; init; }

    public string? Speed { get; init; }

    public string? Verbosity { get; init; }

    public string? ReasoningContext { get; init; }

    public int? MaxOutputTokens { get; init; }

    public float? Temperature { get; init; }
}

/// <summary>
/// Diagnostic, metadata-only description of the effective routing of a chat task after merging the settings of the task, models,
/// providers and the global sections <c>Retry</c>, <c>Failover</c>, <c>Transport</c>, <c>Tools</c> and <c>Compliance</c>.
/// Contains no API keys, addresses with tokens, system instructions or prompt text, and makes no network calls.
/// </summary>
public sealed record EffectiveTaskRoute
{
    public required string Task { get; init; }

    public required IReadOnlyList<EffectiveModelRoute> Candidates { get; init; }

    public EffectiveModelRoute Primary => Candidates[0];

    public bool Sensitive { get; init; }

    public string? Residency { get; init; }

    public ComplianceMode ComplianceMode { get; init; }

    /// <summary>How many candidates in the route have credentials (a state other than <see cref="ModelState.NotConfigured"/>).</summary>
    public int ConfiguredCandidateCount { get; init; }

    /// <summary>Effective number of retries of transient errors (<see cref="TaskOptions.MaxRetries"/> or <see cref="RetryOptions.MaxRetries"/>, non-negative).</summary>
    public int MaxRetries { get; init; }

    /// <summary>Limit of retries after a timeout on a model when another candidate is available (<see cref="RetryOptions.TimeoutRetriesWithFallback"/>).</summary>
    public int TimeoutRetriesWithFallback { get; init; }

    /// <summary>
    /// Limit of retries after 429, 5xx and broken connections on a model when another healthy candidate is available
    /// (<see cref="TaskOptions.MaxRetries"/> or <see cref="RetryOptions.RetriesWithFallback"/>, at most <see cref="MaxRetries"/>).
    /// </summary>
    public int RetriesWithFallback { get; init; }

    /// <summary>Longest Retry-After to wait for when another healthy candidate is available (<see cref="RetryOptions.MaxRetryAfterSecondsWithFallback"/>).</summary>
    public int MaxRetryAfterSecondsWithFallback { get; init; }

    /// <summary>
    /// Effective number of retries after a timeout on the first configured candidate: <c>0</c> when no candidate has credentials,
    /// <c>min(MaxRetries, TimeoutRetriesWithFallback)</c> when at least two are configured, or <c>MaxRetries</c> when exactly one
    /// candidate is configured.
    /// </summary>
    public int EffectivePrimaryTimeoutRetries { get; init; }

    public int RetryBaseDelayMs { get; init; }

    public int RetryMaxDelayMs { get; init; }

    public int MaxRetryAfterSeconds { get; init; }

    /// <summary>Configured hedging delay of the task in seconds; <see langword="null"/> when hedging is off or blocked by <see cref="StopOnBillingFailure"/> or by the reliability policy of the gateway used by one of the models.</summary>
    public double? HedgeAfterSeconds { get; init; }

    /// <summary>Whether hedging can actually take effect (finite <see cref="HedgeAfterSeconds"/> &gt; 0 and at least 2 configured candidates).</summary>
    public bool HedgingActive { get; init; }

    public int HedgeMaxInputTokens { get; init; }

    public int BreakAfterFailures { get; init; }

    public int BreakSeconds { get; init; }

    public int MaxBreakSeconds { get; init; }

    public bool FailoverOnContentFilter { get; init; }

    public bool StopOnBillingFailure { get; init; }

    public int? RoundTimeoutSeconds { get; init; }

    public int? CheckTimeoutSeconds { get; init; }

    public int KeepAliveSeconds { get; init; }

    public int MaxToolRounds { get; init; }

    public int? MaxToolCalls { get; init; }

    public int? MaxWriteCalls { get; init; }

    public ToolErrorMode ToolErrors { get; init; }

    public bool FailOnParallelToolCalls { get; init; }

    public bool ConcurrentToolInvocation { get; init; }

    public bool DetailedToolErrors { get; init; }

    public bool HasEmptyTurnNudge { get; init; }

    public bool HasInstructions { get; init; }

    public bool ToolPreselectionRequested { get; init; }

    public int ToolPreselectAbove { get; init; }

    /// <summary>Whether <see cref="Tools.IToolSelector"/> is registered in the DI container (<see langword="null"/> when the implementation could not check).</summary>
    public bool? ToolSelectorRegistered { get; init; }

    /// <summary>Whether the requested tool preselection is skipped because of the <see cref="Sensitive"/> or <see cref="Residency"/> requirement in the current compliance mode.</summary>
    public bool ToolPreselectionBlockedByCompliance { get; init; }

    /// <summary>Whether the tool preselection layer is actually active in this task's pipeline.</summary>
    public bool ToolPreselectionActive { get; init; }

    public bool HasCompaction { get; init; }

    public string? CompactionSummaryTask { get; init; }

    public int? CompactionThresholdTokens { get; init; }

    public bool TelemetryEnabled { get; init; }

    /// <summary>Readable, deterministic text description of the effective route (without secrets or prompt content).</summary>
    public string Describe()
    {
        var ic = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(448);
        sb.Append(string.Create(ic,
            $"Task: {Task} | compliance={ComplianceMode} | residency={Residency ?? "any"} | sensitive={Sensitive} | stopOnBillingFailure={StopOnBillingFailure} | configured={ConfiguredCandidateCount}/{Candidates.Count}"));
        sb.AppendLine();
        for (var i = 0; i < Candidates.Count; i++)
        {
            var c = Candidates[i];
            sb.Append(string.Create(ic,
                $"  #{i + 1} {c.ModelAlias} -> {c.Provider} ({c.ProviderType}) / {c.ModelId} [state={c.State}, local={c.Local}, residency={c.Residency ?? "-"}, pricing={(c.HasPricing ? c.PricingCurrency ?? "yes" : "none")}, timeout={c.RequestTimeoutSeconds}s, headers={c.HeadersTimeoutSeconds}s, idle={c.StreamIdleTimeoutSeconds}s"));
            if (c.StrictTools is { } strict)
            {
                sb.Append(strict ? ", strictTools=true" : ", strictTools=false");
            }

            if (c.Effort is not null || c.Reasoning is not null)
            {
                sb.Append($", reasoning={c.Effort ?? c.Reasoning?.ToString()}");
            }

            if (c.MinEffort is not null || c.MinReasoning is not null)
            {
                sb.Append($", minReasoning={c.MinEffort ?? c.MinReasoning?.ToString()}");
            }

            if (c.Speed is not null)
            {
                sb.Append($", speed={c.Speed}");
            }

            if (c.Verbosity is not null)
            {
                sb.Append($", verbosity={c.Verbosity}");
            }

            if (c.ReasoningContext is not null)
            {
                sb.Append($", reasoningContext={c.ReasoningContext}");
            }

            if (c.MaxOutputTokens is { } maxOut)
            {
                sb.Append(string.Create(ic, $", maxOutput={maxOut}"));
            }

            if (c.Temperature is { } temp)
            {
                sb.Append(string.Create(ic, $", temperature={temp:0.###}"));
            }

            sb.AppendLine("]");
        }

        sb.Append(string.Create(ic,
            $"  Retry: max={MaxRetries} (withFallback={RetriesWithFallback}), primaryTimeoutRetries={EffectivePrimaryTimeoutRetries} (withFallback={TimeoutRetriesWithFallback}), delay={RetryBaseDelayMs}..{RetryMaxDelayMs}ms, maxRetryAfter={MaxRetryAfterSeconds}s (withFallback={MaxRetryAfterSecondsWithFallback}s)"));
        sb.AppendLine();
        sb.Append(string.Create(ic,
            $"  Failover: breakAfter={BreakAfterFailures}, break={BreakSeconds}..{MaxBreakSeconds}s, onContentFilter={FailoverOnContentFilter} | Hedge: {(HedgeAfterSeconds is { } h ? string.Create(ic, $"{h:0.###}s (active={HedgingActive}, maxInput={HedgeMaxInputTokens})") : "off")} | RoundTimeout: {(RoundTimeoutSeconds is { } rt ? string.Create(ic, $"{rt}s") : "none")} | KeepAlive: {KeepAliveSeconds}s"));
        sb.AppendLine();
        var preselectionText = !ToolPreselectionRequested
            ? "off"
            : ToolSelectorRegistered == false
                ? "off (no-selector)"
                : ToolPreselectionBlockedByCompliance
                    ? "blocked-by-compliance"
                    : string.Create(ic, $"above-{ToolPreselectAbove}");
        sb.Append(string.Create(ic,
            $"  Tools: maxRounds={MaxToolRounds}, maxCalls={(MaxToolCalls?.ToString(ic) ?? "unlimited")}, maxWrites={(MaxWriteCalls?.ToString(ic) ?? "unlimited")}, errors={ToolErrors}, failParallel={FailOnParallelToolCalls}, concurrent={ConcurrentToolInvocation}, detailedErrors={DetailedToolErrors}, preselection={preselectionText}, nudge={HasEmptyTurnNudge}, instructions={HasInstructions}"));
        sb.AppendLine();
        sb.Append(string.Create(ic,
            $"  Compaction: {(HasCompaction ? string.Create(ic, $"summary={CompactionSummaryTask}, threshold={CompactionThresholdTokens}") : "off")} | Telemetry: {TelemetryEnabled}"));
        return sb.ToString();
    }

    public bool Equals(EffectiveTaskRoute? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || !string.Equals(Task, other.Task, StringComparison.Ordinal)
            || Candidates.Count != other.Candidates.Count
            || Sensitive != other.Sensitive
            || !string.Equals(Residency, other.Residency, StringComparison.Ordinal)
            || ComplianceMode != other.ComplianceMode
            || ConfiguredCandidateCount != other.ConfiguredCandidateCount
            || MaxRetries != other.MaxRetries
            || TimeoutRetriesWithFallback != other.TimeoutRetriesWithFallback
            || RetriesWithFallback != other.RetriesWithFallback
            || MaxRetryAfterSecondsWithFallback != other.MaxRetryAfterSecondsWithFallback
            || EffectivePrimaryTimeoutRetries != other.EffectivePrimaryTimeoutRetries
            || RetryBaseDelayMs != other.RetryBaseDelayMs
            || RetryMaxDelayMs != other.RetryMaxDelayMs
            || MaxRetryAfterSeconds != other.MaxRetryAfterSeconds
            || HedgeAfterSeconds != other.HedgeAfterSeconds
            || HedgingActive != other.HedgingActive
            || HedgeMaxInputTokens != other.HedgeMaxInputTokens
            || BreakAfterFailures != other.BreakAfterFailures
            || BreakSeconds != other.BreakSeconds
            || MaxBreakSeconds != other.MaxBreakSeconds
            || FailoverOnContentFilter != other.FailoverOnContentFilter
            || StopOnBillingFailure != other.StopOnBillingFailure
            || RoundTimeoutSeconds != other.RoundTimeoutSeconds
            || CheckTimeoutSeconds != other.CheckTimeoutSeconds
            || KeepAliveSeconds != other.KeepAliveSeconds
            || MaxToolRounds != other.MaxToolRounds
            || MaxToolCalls != other.MaxToolCalls
            || MaxWriteCalls != other.MaxWriteCalls
            || ToolErrors != other.ToolErrors
            || FailOnParallelToolCalls != other.FailOnParallelToolCalls
            || ConcurrentToolInvocation != other.ConcurrentToolInvocation
            || DetailedToolErrors != other.DetailedToolErrors
            || HasEmptyTurnNudge != other.HasEmptyTurnNudge
            || HasInstructions != other.HasInstructions
            || ToolPreselectionRequested != other.ToolPreselectionRequested
            || ToolPreselectAbove != other.ToolPreselectAbove
            || ToolSelectorRegistered != other.ToolSelectorRegistered
            || ToolPreselectionBlockedByCompliance != other.ToolPreselectionBlockedByCompliance
            || ToolPreselectionActive != other.ToolPreselectionActive
            || HasCompaction != other.HasCompaction
            || !string.Equals(CompactionSummaryTask, other.CompactionSummaryTask, StringComparison.Ordinal)
            || CompactionThresholdTokens != other.CompactionThresholdTokens
            || TelemetryEnabled != other.TelemetryEnabled)
        {
            return false;
        }

        for (var i = 0; i < Candidates.Count; i++)
        {
            if (!Candidates[i].Equals(other.Candidates[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Task, StringComparer.Ordinal);
        foreach (var candidate in Candidates)
        {
            hash.Add(candidate);
        }

        hash.Add(Sensitive);
        hash.Add(Residency, StringComparer.Ordinal);
        hash.Add(ComplianceMode);
        hash.Add(ConfiguredCandidateCount);
        hash.Add(MaxRetries);
        hash.Add(TimeoutRetriesWithFallback);
        hash.Add(RetriesWithFallback);
        hash.Add(MaxRetryAfterSecondsWithFallback);
        hash.Add(EffectivePrimaryTimeoutRetries);
        hash.Add(HedgeAfterSeconds);
        hash.Add(HedgingActive);
        hash.Add(StopOnBillingFailure);
        hash.Add(RoundTimeoutSeconds);
        hash.Add(MaxToolRounds);
        hash.Add(MaxToolCalls);
        hash.Add(MaxWriteCalls);
        hash.Add(ToolPreselectionActive);
        hash.Add(HasCompaction);
        hash.Add(TelemetryEnabled);
        return hash.ToHashCode();
    }

    internal static EffectiveTaskRoute FromCatalog(
        TaskRoute route,
        ZiarnoOptions options,
        ZiarnoCompliance.Resolution compliance,
        IReadOnlyList<ModelStatus> statuses,
        bool? toolSelectorRegistered = null)
    {
        var states = IndexStates(statuses);
        var candidates = new EffectiveModelRoute[route.Candidates.Count];
        var configured = 0;

        for (var i = 0; i < route.Candidates.Count; i++)
        {
            var m = route.Candidates[i];
            options.Models.TryGetValue(m.ModelAlias, out var modelOptions);
            options.Providers.TryGetValue(m.Provider, out var providerOptions);
            var state = states.TryGetValue(m.ModelAlias, out var s) ? s : ModelState.Healthy;
            if (state != ModelState.NotConfigured)
            {
                configured++;
            }

            var requestTimeout = route.TimeoutSeconds ?? providerOptions?.TimeoutSeconds ?? 600;
            var headersTimeout = route.HeadersTimeoutSeconds
                ?? ParseIntSetting(providerOptions, "HeadersTimeoutSeconds", DefaultHeadersTimeoutSeconds(m.ProviderType));
            var idleTimeout = ParseIntSetting(providerOptions, "StreamIdleTimeoutSeconds", 300);
            var strictTools = ResolveStrictTools(m.ProviderType, m.StrictTools, providerOptions);

            // Same as ModelDefaultsChatClient.Apply: the reasoning level never drops below the model's MinReasoning.
            var effectiveReasoning = m.Reasoning is { } req && m.MinReasoning is { } min && req < min
                ? min
                : m.Reasoning;
            if (m.MinEffort is not null && m.MinReasoning is { } minForEffort
                && (effectiveReasoning is null || effectiveReasoning < minForEffort))
            {
                effectiveReasoning = minForEffort;
            }

            var modelResidency = string.IsNullOrWhiteSpace(modelOptions?.Residency) ? null : modelOptions.Residency.Trim();

            candidates[i] = new EffectiveModelRoute
            {
                ModelAlias = m.ModelAlias,
                Provider = m.Provider,
                ProviderType = m.ProviderType,
                ModelId = m.ModelId,
                Local = m.Local,
                Residency = modelResidency,
                HasPricing = m.Pricing is not null,
                PricingCurrency = m.Pricing?.Currency,
                State = state,
                RequestTimeoutSeconds = requestTimeout,
                HeadersTimeoutSeconds = headersTimeout,
                StreamIdleTimeoutSeconds = idleTimeout,
                StrictTools = strictTools,
                Reasoning = effectiveReasoning,
                MinReasoning = m.MinReasoning,
                Effort = m.Effort,
                MinEffort = m.MinEffort,
                Speed = m.Speed,
                Verbosity = m.Verbosity,
                ReasoningContext = m.ReasoningContext,
                MaxOutputTokens = m.MaxOutputTokens,
                Temperature = m.Temperature,
            };
        }

        var maxRetries = Math.Max(0, route.MaxRetries ?? options.Retry.MaxRetries);
        var timeoutRetriesWithFallback = Math.Max(0, options.Retry.TimeoutRetriesWithFallback);
        var effectivePrimaryTimeoutRetries = configured == 0
            ? 0
            : configured > 1 ? Math.Min(maxRetries, timeoutRetriesWithFallback) : maxRetries;

        var complianceBlocksPreselection = (route.Sensitive && (compliance.Strict || !compliance.RelaxSensitive))
            || (compliance.Strict && route.Residency is not null);
        var preselectionBlocked = route.ToolPreselection && toolSelectorRegistered != false && complianceBlocksPreselection;
        var preselectionActive = route.ToolPreselection && toolSelectorRegistered != false && !complianceBlocksPreselection;

        var hedgeActive = route.HedgeAfterSeconds is { } hedge && double.IsFinite(hedge) && hedge > 0 && configured > 1;
        var hasInstructions = route.Candidates.Count > 0 && !string.IsNullOrEmpty(route.Candidates[0].Instructions);

        return new EffectiveTaskRoute
        {
            Task = route.Task,
            Candidates = Array.AsReadOnly(candidates),
            Sensitive = route.Sensitive,
            Residency = route.Residency,
            ComplianceMode = compliance.Mode,
            ConfiguredCandidateCount = configured,
            MaxRetries = maxRetries,
            TimeoutRetriesWithFallback = timeoutRetriesWithFallback,
            RetriesWithFallback = route.MaxRetries is null ? Math.Min(maxRetries, Math.Max(0, options.Retry.RetriesWithFallback)) : maxRetries,
            MaxRetryAfterSecondsWithFallback = route.MaxRetries is null
                ? Math.Min(options.Retry.MaxRetryAfterSeconds, options.Retry.MaxRetryAfterSecondsWithFallback) : options.Retry.MaxRetryAfterSeconds,
            EffectivePrimaryTimeoutRetries = effectivePrimaryTimeoutRetries,
            RetryBaseDelayMs = options.Retry.BaseDelayMs,
            RetryMaxDelayMs = options.Retry.MaxDelayMs,
            MaxRetryAfterSeconds = options.Retry.MaxRetryAfterSeconds,
            HedgeAfterSeconds = route.HedgeAfterSeconds,
            HedgingActive = hedgeActive,
            HedgeMaxInputTokens = options.Failover.HedgeMaxInputTokens,
            BreakAfterFailures = options.Failover.BreakAfterFailures,
            BreakSeconds = options.Failover.BreakSeconds,
            MaxBreakSeconds = Math.Max(options.Failover.BreakSeconds, options.Failover.MaxBreakSeconds),
            FailoverOnContentFilter = options.Failover.OnContentFilter,
            StopOnBillingFailure = route.StopOnBillingFailure,
            RoundTimeoutSeconds = route.RoundTimeoutSeconds,
            CheckTimeoutSeconds = route.CheckTimeoutSeconds,
            KeepAliveSeconds = options.Transport.KeepAliveSeconds,
            MaxToolRounds = route.MaxToolRounds,
            MaxToolCalls = route.MaxToolCalls,
            MaxWriteCalls = route.MaxWriteCalls,
            ToolErrors = route.ToolErrors,
            FailOnParallelToolCalls = route.FailOnParallelToolCalls,
            ConcurrentToolInvocation = options.Tools.Concurrent,
            DetailedToolErrors = options.Tools.DetailedErrors,
            HasEmptyTurnNudge = !string.IsNullOrEmpty(route.EmptyTurnNudge),
            HasInstructions = hasInstructions,
            ToolPreselectionRequested = route.ToolPreselection,
            ToolPreselectAbove = options.Tools.PreselectAbove,
            ToolSelectorRegistered = toolSelectorRegistered,
            ToolPreselectionBlockedByCompliance = preselectionBlocked,
            ToolPreselectionActive = preselectionActive,
            HasCompaction = route.Compaction is not null,
            CompactionSummaryTask = route.Compaction?.SummaryTask,
            CompactionThresholdTokens = route.Compaction?.ThresholdTokens,
            TelemetryEnabled = options.Telemetry,
        };
    }

    /// <summary>Default derivation from <see cref="TaskRoute"/> alone (for custom or test implementations of <see cref="IZiarno"/>).</summary>
    internal static EffectiveTaskRoute FromTaskRoute(
        TaskRoute route,
        IReadOnlyList<ModelStatus>? statuses = null,
        ComplianceReport? compliance = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        var resolution = compliance is not null
            ? new ZiarnoCompliance.Resolution(compliance.Mode != ComplianceMode.Relaxed, RelaxSensitive: false, compliance.Source)
            : ZiarnoCompliance.Resolution.StrictDefault;
        return FromCatalog(route, new ZiarnoOptions(), resolution, statuses ?? [], toolSelectorRegistered: null);
    }

    private static Dictionary<string, ModelState> IndexStates(IReadOnlyList<ModelStatus> statuses)
    {
        var map = new Dictionary<string, ModelState>(StringComparer.OrdinalIgnoreCase);
        foreach (var status in statuses)
        {
            map[status.Model] = status.State;
        }

        return map;
    }

    private static int DefaultHeadersTimeoutSeconds(string providerType) =>
        string.Equals(providerType, "Ollama", StringComparison.OrdinalIgnoreCase) ? 180 : 120;

    private static int ParseIntSetting(ProviderOptions? options, string key, int fallback) =>
        options is not null
        && options.Settings.TryGetValue(key, out var raw)
        && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static bool? ResolveStrictTools(string providerType, bool? taskOverride, ProviderOptions? providerOptions)
    {
        if (string.Equals(providerType, "OpenAI", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerType, "AzureOpenAI", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerType, "Anthropic", StringComparison.OrdinalIgnoreCase))
        {
            if (taskOverride is { } explicitTask)
            {
                return explicitTask;
            }

            return providerOptions is not null
                && providerOptions.Settings.TryGetValue("StrictTools", out var raw)
                && bool.TryParse(raw, out var parsed)
                ? parsed
                : true;
        }

        if (string.Equals(providerType, "OpenAICompatible", StringComparison.OrdinalIgnoreCase))
        {
            if (taskOverride is { } explicitTask)
            {
                return explicitTask;
            }

            return providerOptions is not null
                && providerOptions.Settings.TryGetValue("StrictTools", out var raw)
                && bool.TryParse(raw, out var parsed)
                ? parsed
                : false;
        }

        return null;
    }
}

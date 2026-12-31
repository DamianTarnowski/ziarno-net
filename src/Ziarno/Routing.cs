using System.Globalization;
using Microsoft.Extensions.AI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>
/// The model a task call goes to, after the task settings are merged with the model settings. For reading only: the objects inside, such as
/// <see cref="Pricing"/>, belong to the running configuration, and changing them is not a supported way to change settings.
/// </summary>
public sealed record ModelRoute(
    string ModelAlias,
    string Provider,
    string ProviderType,
    string ModelId,
    ReasoningEffort? Reasoning,
    ReasoningEffort? MinReasoning,
    int? MaxOutputTokens,
    float? Temperature,
    string? Instructions,
    bool Local,
    ModelPricing? Pricing)
{
    internal LiteLlmPinnedRequest? LiteLlmPin { get; init; }

    /// <summary>Verbosity of Responses API answers from the task (<see cref="TaskOptions.Verbosity"/>).</summary>
    public string? Verbosity { get; init; }

    /// <summary>Responses API reasoning context from the task (<see cref="TaskOptions.ReasoningContext"/>).</summary>
    public string? ReasoningContext { get; init; }

    /// <summary>Raw effort level <c>max</c> from the task or model configuration (<see cref="ZiarnoKeys.Effort"/>).</summary>
    public string? Effort { get; init; }

    /// <summary>Lower bound <c>max</c> from <see cref="ModelOptions.MinReasoning"/>.</summary>
    public string? MinEffort { get; init; }

    /// <summary>Speed mode from the task or model (<see cref="TaskOptions.Speed"/>, <see cref="ModelOptions.Speed"/>).</summary>
    public string? Speed { get; init; }

    /// <summary>Strict mode of tools from the task (<see cref="TaskOptions.StrictTools"/>); null — the provider's setting.</summary>
    public bool? StrictTools { get; init; }

    /// <summary>Prompt cache time to live from the task (<see cref="TaskOptions.PromptCacheTtl"/>: <c>5m</c>, <c>1h</c> or <c>off</c>).</summary>
    public string? PromptCacheTtl { get; init; }

    /// <summary>Explicit rolling cache breakpoint on the conversation history from the task (<see cref="TaskOptions.CacheConversationPrefix"/>).</summary>
    public bool? CacheConversationPrefix { get; init; }
}

/// <summary>Task route: the primary model and the fallbacks in order.</summary>
public sealed record TaskRoute(string Task, IReadOnlyList<ModelRoute> Candidates, bool Sensitive, int MaxToolRounds)
{
    public ModelRoute Primary => Candidates[0];

    /// <summary>Whether the task uses tool preselection (<see cref="TaskOptions.ToolPreselection"/>).</summary>
    public bool ToolPreselection { get; init; } = true;

    /// <summary>Hedging of the task in seconds (null — disabled): from the task or from <c>Failover</c> (<see cref="TaskOptions.HedgeAfterSeconds"/>).</summary>
    public double? HedgeAfterSeconds { get; init; }

    internal bool StopOnBillingFailure { get; init; }
    internal bool UseLiteLlmBudgetPolicy { get; init; }
    internal ModelRoute? LiteLlmBudgetLocalModel { get; init; }

    /// <summary>Timeout of a non-streaming call in the task (<see cref="TaskOptions.TimeoutSeconds"/>); null — the provider's timeout.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Timeout for the stream headers in the task (<see cref="TaskOptions.HeadersTimeoutSeconds"/>); null — the provider's timeout.</summary>
    public int? HeadersTimeoutSeconds { get; init; }

    /// <summary>Limit of tool calls in a turn (<see cref="TaskOptions.MaxToolCalls"/>); null — no limit.</summary>
    public int? MaxToolCalls { get; init; }

    /// <summary>Limit of attempts to execute writes in a turn (<see cref="TaskOptions.MaxWriteCalls"/>); null — no limit.</summary>
    public int? MaxWriteCalls { get; init; }

    /// <summary>Tool call errors: passed to the model or thrown as an exception (<see cref="TaskOptions.ToolErrors"/>).</summary>
    public ToolErrorMode ToolErrors { get; init; }

    /// <summary>Several calls in one round when that is forbidden are an error in <c>Fail</c> mode (<see cref="TaskOptions.FailOnParallelToolCalls"/>).</summary>
    public bool FailOnParallelToolCalls { get; init; }

    /// <summary>Timeout of one model round (<see cref="TaskOptions.RoundTimeoutSeconds"/>); null — no limit.</summary>
    public int? RoundTimeoutSeconds { get; init; }

    /// <summary>Nudge after an empty turn (task or <c>Tools:EmptyTurnNudge</c>); null or empty — disabled.</summary>
    public string? EmptyTurnNudge { get; init; }

    /// <summary>
    /// Required data residency (<see cref="TaskOptions.Residency"/> or <see cref="ComplianceOptions.Residency"/>);
    /// null — no requirement.
    /// </summary>
    public string? Residency { get; init; }

    /// <summary>Timeout for checking the task in <c>CheckAsync</c> (<see cref="TaskOptions.CheckTimeoutSeconds"/>); null — computed.</summary>
    public int? CheckTimeoutSeconds { get; init; }

    /// <summary>Compaction of long conversations (<see cref="TaskOptions.Compaction"/>); null — disabled.</summary>
    public CompactionOptions? Compaction { get; init; }

    /// <summary>Number of retries in the task (<see cref="TaskOptions.MaxRetries"/>); null — <see cref="RetryOptions.MaxRetries"/>.</summary>
    public int? MaxRetries { get; init; }
}

/// <summary>Route of an embedding model, for reading only (see <see cref="ModelRoute"/>).</summary>
public sealed record EmbeddingRoute(
    string Name,
    string Provider,
    string ProviderType,
    string ModelId,
    int? Dimensions,
    int BatchSize,
    bool Local,
    ModelPricing? Pricing)
{
    /// <summary>Maximum estimated token budget of one embedding batch; <c>null</c> — no batch token limit.</summary>
    public int? MaxTokensPerBatch { get; init; }

    /// <summary>Maximum estimated number of tokens of a single text; <c>null</c> — no local check before sending.</summary>
    public int? MaxTokensPerItem { get; init; }
}

/// <summary>Configuration turned into routes, validated once at startup.</summary>
internal sealed class ZiarnoCatalog
{
    private readonly Dictionary<string, TaskRoute> _tasks;
    private readonly Dictionary<string, EmbeddingRoute> _embeddings;
    private readonly Dictionary<string, ModelPricing?> _pricing;

    private ZiarnoCatalog(
        ZiarnoOptions options,
        Dictionary<string, TaskRoute> tasks,
        Dictionary<string, EmbeddingRoute> embeddings,
        Dictionary<string, ModelPricing?> pricing,
        List<string> warnings)
    {
        Options = options;
        _tasks = tasks;
        _embeddings = embeddings;
        Warnings = warnings;
        _pricing = pricing;
    }

    public ZiarnoOptions Options { get; }

    /// <summary>Warnings from the build (e.g. retired models that were replaced), to be logged at startup.</summary>
    public IReadOnlyList<string> Warnings { get; }

    public IReadOnlyCollection<string> TaskNames => _tasks.Keys;

    public TaskRoute GetTask(string task)
    {
        if (_tasks.TryGetValue(task, out var route))
        {
            return route;
        }

        var known = _tasks.Count == 0 ? "(no tasks in the configuration)" : string.Join(", ", _tasks.Keys.Order());
        throw new InvalidOperationException(
            $"Ziarno: there is no task '{task}' in the configuration (Ziarno:Tasks). Available: {known}.");
    }

    public bool TryGetTask(string task, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskRoute? route) =>
        _tasks.TryGetValue(task, out route);

    public EmbeddingRoute GetEmbeddings(string name)
    {
        if (_embeddings.TryGetValue(name, out var route))
        {
            return route;
        }

        var known = _embeddings.Count == 0 ? "(none)" : string.Join(", ", _embeddings.Keys.Order());
        throw new InvalidOperationException(
            $"Ziarno: there is no embedding model '{name}' in the configuration (Ziarno:Embeddings). Available: {known}.");
    }

    /// <summary>Ad hoc route for a single model (for experiments and model comparisons).</summary>
    public TaskRoute ForModel(string modelAlias)
    {
        if (!Options.Models.ContainsKey(modelAlias))
        {
            throw new InvalidOperationException(
                $"Ziarno: there is no model '{modelAlias}' in the configuration (Ziarno:Models). Available: {string.Join(", ", Options.Models.Keys.Order())}.");
        }

        var task = new TaskOptions { Model = modelAlias };
        var name = "model:" + modelAlias;
        return new TaskRoute(name, [BuildModelRoute(Options, name, modelAlias, task, _pricing, [])], false, Options.Tools.MaxRounds)
        {
            EmptyTurnNudge = Options.Tools.EmptyTurnNudge,
            Residency = ZiarnoCompliance.Required(null, Options.Compliance.Residency),
        };
    }

    public ModelPricing? PricingFor(string modelAlias) =>
        _pricing.TryGetValue(modelAlias, out var pricing) ? pricing : null;

    /// <summary>
    /// Builds the catalog or throws an exception listing all configuration errors at once. <paramref name="compliance"/> is the compliance
    /// mode; null — strict (violations of residency and <c>Sensitive</c> are errors).
    /// </summary>
    public static ZiarnoCatalog Build(
        ZiarnoOptions options, IReadOnlyCollection<string> providerTypes, ZiarnoCompliance.Resolution? compliance = null)
    {
        var errors = Validate(options, providerTypes, compliance);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Ziarno: invalid configuration:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => " - " + e)));
        }

        var warnings = new List<string>();
        if (options is { Providers.Count: 0, Models.Count: 0, Tasks.Count: 0, Embeddings.Count: 0 })
        {
            warnings.Add("Ziarno: the configuration has no providers, models or tasks. If you expected some, check that the section Ziarno exists, "
                + "that appsettings.json is copied to the output and that the content root of the application is right.");
        }

        var pricing = new Dictionary<string, ModelPricing?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, model) in options.Models)
        {
            pricing[alias] = ResolvePricing(options, model, MapRetired(options, model.Model, []));
        }

        var tasks = new Dictionary<string, TaskRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, task) in options.Tasks)
        {
            var candidates = new List<ModelRoute> { BuildModelRoute(options, name, task.Model, task, pricing, warnings) };
            // A model that is already in the route would only be asked again right after it failed.
            candidates.AddRange(task.Fallback.Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !string.Equals(f, task.Model, StringComparison.OrdinalIgnoreCase))
                .Select(f => BuildModelRoute(options, name, f, task, pricing, warnings)));
            tasks[name] = new TaskRoute(name, candidates, task.Sensitive, task.MaxToolRounds ?? options.Tools.MaxRounds)
            {
                ToolPreselection = task.ToolPreselection,
                HedgeAfterSeconds = !task.StopOnBillingFailure && !task.UseLiteLlmBudgetPolicy
                    && (task.HedgeAfterSeconds ?? options.Failover.HedgeAfterSeconds) is > 0 and var hedge ? hedge : null,
                StopOnBillingFailure = task.StopOnBillingFailure,
                UseLiteLlmBudgetPolicy = task.UseLiteLlmBudgetPolicy,
                LiteLlmBudgetLocalModel = task.LiteLlmBudgetLocalModel is { } budgetModel
                    ? BuildModelRoute(options, name, budgetModel, task, pricing, warnings) : null,
                TimeoutSeconds = task.TimeoutSeconds,
                HeadersTimeoutSeconds = task.HeadersTimeoutSeconds,
                MaxToolCalls = task.MaxToolCalls,
                MaxWriteCalls = task.MaxWriteCalls,
                ToolErrors = task.ToolErrors,
                FailOnParallelToolCalls = task.FailOnParallelToolCalls,
                RoundTimeoutSeconds = task.RoundTimeoutSeconds,
                EmptyTurnNudge = task.EmptyTurnNudge ?? options.Tools.EmptyTurnNudge,
                Residency = ZiarnoCompliance.Required(task.Residency, options.Compliance.Residency),
                CheckTimeoutSeconds = task.CheckTimeoutSeconds,
                Compaction = task.Compaction,
                MaxRetries = task.MaxRetries,
            };
        }

        var embeddings = new Dictionary<string, EmbeddingRoute>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, e) in options.Embeddings)
        {
            var provider = options.Providers[e.Provider];
            var effectiveModel = MapRetired(options, e.Model, warnings);
            var resolved = ResolveEmbeddingPricing(options, e, effectiveModel);
            pricing.TryAdd("embeddings:" + name, resolved);
            embeddings[name] = new EmbeddingRoute(
                name, e.Provider, provider.Type, effectiveModel, e.Dimensions, e.BatchSize ?? 128, e.Local, resolved)
            {
                MaxTokensPerBatch = e.MaxTokensPerBatch,
                MaxTokensPerItem = e.MaxTokensPerItem,
            };
        }

        return new ZiarnoCatalog(options, tasks, embeddings, pricing, warnings.Distinct().ToList());
    }

    /// <summary>
    /// All configuration errors (empty = valid): structure errors always, and violations of requirements (residency, <c>Sensitive</c>) only
    /// when they stop startup in the given compliance mode (null — strict mode: all of them).
    /// </summary>
    public static List<string> Validate(
        ZiarnoOptions options, IReadOnlyCollection<string> providerTypes, ZiarnoCompliance.Resolution? compliance = null)
    {
        var errors = new List<string>();
        var types = new HashSet<string>(providerTypes, StringComparer.OrdinalIgnoreCase);
        var referenced = ReferencedProviders(options);

        if (options.AuditSchema is { } auditSchema && !Audit.AiAuditSchema.IsKnown(auditSchema))
        {
            errors.Add($"AuditSchema: {auditSchema} — allowed values are 1 and 2.");
        }

        if (options.Transport.KeepAliveSeconds is < 0 or > 7200)
        {
            errors.Add($"Transport:KeepAliveSeconds: {options.Transport.KeepAliveSeconds} — allowed values are 0 (disabled) to 7200 s.");
        }

        foreach (var (name, provider) in options.Providers)
        {
            if (string.IsNullOrWhiteSpace(provider.Type))
            {
                // A key without a type (e.g. from shared user secrets) for a provider the application does not use does not block startup.
                if (referenced.Contains(name))
                {
                    errors.Add($"Providers:{name}: Type is missing.");
                }
            }
            else if (!types.Contains(provider.Type))
            {
                var known = types.Count == 0 ? "none — add e.g. .AddOpenAI() or .AddOllama()" : string.Join(", ", types.Order());
                errors.Add(PackageOf(provider.Type) is { } package
                    ? $"Providers:{name}: type '{provider.Type}' is in the package Ziarno.{package}. Install it and add .Add{package}() after AddZiarno(…) (registered: {known})."
                    : $"Providers:{name}: unknown type '{provider.Type}' (registered: {known}).");
            }

            Providers.PrivateNetworkHttp.ValidateProvider(name, provider, referenced.Contains(name), errors);
            if (provider.TimeoutSeconds is <= 0 or > TimerLimits.MaxSeconds)
            {
                errors.Add($"Providers:{name}: TimeoutSeconds must be from 1 to {TimerLimits.MaxSeconds} (omit it for the default).");
            }

            foreach (var setting in (string[])["HeadersTimeoutSeconds", "StreamIdleTimeoutSeconds"])
            {
                if (provider.Settings.TryGetValue(setting, out var raw) && !string.IsNullOrWhiteSpace(raw)
                    && !(int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= TimerLimits.MaxSeconds))
                {
                    errors.Add($"Providers:{name}:Settings:{setting}: '{raw}' must be a whole number from 1 to {TimerLimits.MaxSeconds} (omit it for the default).");
                }
            }

            if (provider.ApiKey?.Any(c => c is < ' ' or > '~') == true)
            {
                errors.Add($"Providers:{name}: ApiKey contains a character that cannot be sent in a header (a line break inside, a non-ASCII letter).");
            }
        }

        foreach (var (name, model) in options.Models)
        {
            if (!options.Providers.ContainsKey(model.Provider))
            {
                errors.Add($"Models:{name}: provider '{model.Provider}' does not exist in Providers.");
            }

            if (string.IsNullOrWhiteSpace(model.Model))
            {
                errors.Add($"Models:{name}: Model is missing (identifier/deployment at the provider).");
            }

            if (model.LiteLlmPin is { } pin)
            {
                if (!LiteLlmPinnedRequest.IsRevisionPart(pin.DeploymentId) || !LiteLlmPinnedRequest.IsRevisionPart(pin.ModelRevision)
                    || !LiteLlmPinnedRequest.IsRevisionPart(pin.GatewayVersion) || !LiteLlmPinnedRequest.IsRevisionPart(pin.ConfigurationRevision)
                    || string.IsNullOrWhiteSpace(pin.Alias) || string.IsNullOrWhiteSpace(pin.UpstreamModel))
                    errors.Add($"Models:{name}:LiteLlmPin requires an alias, a deployment, a model and source revisions.");

                if (options.Transport.LiteLlmAttribution is null || !options.Providers.TryGetValue(model.Provider, out var host)
                    || LiteLlmPinnedRequest.Origin(host.Endpoint) is null
                    || !new[] { "OpenAI", "OpenAICompatible", "Anthropic" }.Contains(host.Type, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"Models:{name}:LiteLlmPin requires an address covered by LiteLlmAttribution and a chat provider supported by the gateway.");
            }

            CheckReasoning(errors, $"Models:{name}:Reasoning", model.Reasoning);
            CheckReasoning(errors, $"Models:{name}:MinReasoning", model.MinReasoning);
            CheckSpeed(errors, $"Models:{name}:Speed", model.Speed);
            model.Pricing?.Validate($"Models:{name}:Pricing", errors);
        }

        foreach (var (name, task) in options.Tasks)
        {
            var aliases = new List<string> { task.Model };
            aliases.AddRange(task.Fallback);
            foreach (var alias in aliases)
            {
                if (alias is null || !options.Models.ContainsKey(alias))   // null from configuration is reported as an error, not an ArgumentNullException
                {
                    errors.Add($"Tasks:{name}: model '{alias}' does not exist in Models.");
                }
            }

            var known = aliases.Where(a => a is not null && options.Models.ContainsKey(a)).Select(a => options.Models[a]).ToArray();
            if (task.LiteLlmApproval is { } approval)
            {
                if (known.Any(model => model.LiteLlmPin is null) || !IsSha256(approval.PromptSha256)
                    || approval.RequiredInputCapacity is <= 0
                    || approval.StreamFilterEvidenceScope is { } scope && !IsSha256(scope))
                    errors.Add($"Tasks:{name}:LiteLlmApproval requires pinned models, a prompt fingerprint and valid conditions.");
            }
            else if (known.Any(model => model.LiteLlmPin is not null))
            {
                errors.Add($"Tasks:{name} requires LiteLlmApproval for a pinned route.");
            }
            if (task.UseLiteLlmBudgetPolicy && (options.Transport.LiteLlmDataClasses is null
                || options.Transport.LiteLlmOnlyEndpoint is null || task.Fallback.Count != 0))
                errors.Add($"Tasks:{name}:UseLiteLlmBudgetPolicy requires a LiteLLM data class profile and a single primary route.");
            if (task.LiteLlmBudgetLocalModel is { } budgetModel
                && (!task.UseLiteLlmBudgetPolicy || task.LiteLlmApproval is not null
                    || !options.Models.TryGetValue(budgetModel, out var local) || !local.Local || local.LiteLlmPin is not null))
                errors.Add($"Tasks:{name}:LiteLlmBudgetLocalModel requires an active budget policy and a separate local route.");

            if (task.CheckTimeoutSeconds is <= 0)
            {
                errors.Add($"Tasks:{name}: CheckTimeoutSeconds must be positive (omit it to have it computed from the task's timeouts).");
            }
            else if (task.CheckTimeoutSeconds is > TimerLimits.MaxSeconds)
            {
                errors.Add($"Tasks:{name}: CheckTimeoutSeconds must be at most {TimerLimits.MaxSeconds}.");
            }

            CheckReasoning(errors, $"Tasks:{name}:Reasoning", task.Reasoning);
            if (task.HedgeAfterSeconds is < 0)
            {
                errors.Add($"Tasks:{name}: HedgeAfterSeconds must not be negative (0 — no hedging).");
            }
            else if (task.HedgeAfterSeconds is > TimerLimits.MaxSeconds)
            {
                errors.Add($"Tasks:{name}: HedgeAfterSeconds must be at most {TimerLimits.MaxSeconds}.");
            }

            if (task.MaxToolRounds is < 1)
            {
                errors.Add($"Tasks:{name}: MaxToolRounds must be ≥ 1.");
            }

            if (task.TimeoutSeconds is <= 0)
            {
                errors.Add($"Tasks:{name}: TimeoutSeconds must be positive (omit it for the provider's timeout).");
            }
            else if (task.TimeoutSeconds is > TimerLimits.MaxSeconds)
            {
                errors.Add($"Tasks:{name}: TimeoutSeconds must be at most {TimerLimits.MaxSeconds}.");
            }

            if (task.HeadersTimeoutSeconds is <= 0)
            {
                errors.Add($"Tasks:{name}: HeadersTimeoutSeconds must be positive (omit it for the provider's timeout).");
            }
            else if (task.HeadersTimeoutSeconds is > TimerLimits.MaxSeconds)
            {
                errors.Add($"Tasks:{name}: HeadersTimeoutSeconds must be at most {TimerLimits.MaxSeconds}.");
            }

            if (task.MaxToolCalls is < 1)
            {
                errors.Add($"Tasks:{name}: MaxToolCalls must be ≥ 1 (omit it for no limit; to use no tools, do not pass them in the call).");
            }

            if (task.MaxWriteCalls is < 1)
            {
                errors.Add($"Tasks:{name}: MaxWriteCalls must be ≥ 1 (omit it for no limit; for no writes use ToolWriteMode.ReadOnly).");
            }

            if (task.RoundTimeoutSeconds is <= 0)
            {
                errors.Add($"Tasks:{name}: RoundTimeoutSeconds must be positive (omit it for no round timeout).");
            }
            else if (task.RoundTimeoutSeconds is > TimerLimits.MaxSeconds)
            {
                errors.Add($"Tasks:{name}: RoundTimeoutSeconds must be at most {TimerLimits.MaxSeconds}.");
            }

            if (task.MaxRetries is < 0)
            {
                errors.Add($"Tasks:{name}: MaxRetries must not be negative (0 — no retries, omit it for Retry:MaxRetries).");
            }

            if (!Enum.IsDefined(task.ToolErrors))
            {
                errors.Add($"Tasks:{name}: ToolErrors — allowed values are Model and Fail.");
            }

            if (task.Verbosity is not null && !Verbosities.Contains(task.Verbosity.Trim()))
            {
                errors.Add($"Tasks:{name}: Verbosity '{task.Verbosity}' — allowed: low, medium, high.");
            }

            if (task.ReasoningContext is not null && !ReasoningContexts.Contains(task.ReasoningContext.Trim()))
            {
                errors.Add($"Tasks:{name}: ReasoningContext '{task.ReasoningContext}' — allowed: auto, all_turns, current_turn.");
            }

            CheckSpeed(errors, $"Tasks:{name}:Speed", task.Speed);
            CheckPromptCacheTtl(errors, $"Tasks:{name}:PromptCacheTtl", task.PromptCacheTtl);

            if (task.Compaction is { } compaction)
            {
                CheckCompaction(errors, options, name, task, compaction);
            }
        }

        foreach (var (name, embedding) in options.Embeddings)
        {
            if (!options.Providers.ContainsKey(embedding.Provider))
            {
                errors.Add($"Embeddings:{name}: provider '{embedding.Provider}' does not exist in Providers.");
            }

            if (string.IsNullOrWhiteSpace(embedding.Model))
            {
                errors.Add($"Embeddings:{name}: Model is missing.");
            }

            if (embedding.BatchSize is <= 0)
            {
                errors.Add($"Embeddings:{name}: BatchSize must be positive.");
            }

            if (embedding.MaxTokensPerBatch is <= 0)
            {
                errors.Add($"Embeddings:{name}: MaxTokensPerBatch must be positive.");
            }

            if (embedding.MaxTokensPerItem is <= 0)
            {
                errors.Add($"Embeddings:{name}: MaxTokensPerItem must be positive.");
            }

            if (embedding.MaxTokensPerItem is int maxPerItem and > 0
                && embedding.MaxTokensPerBatch is int maxPerBatch and > 0
                && maxPerItem > maxPerBatch)
            {
                errors.Add($"Embeddings:{name}: MaxTokensPerItem ({maxPerItem}) must not exceed MaxTokensPerBatch ({maxPerBatch}).");
            }

            embedding.Pricing?.Validate($"Embeddings:{name}:Pricing", errors);
        }

        if (options.Retry.TimeoutRetriesWithFallback < 0)
        {
            errors.Add("Retry:TimeoutRetriesWithFallback must not be negative (0 — fail over immediately when there is a fallback model).");
        }

        if (options.Retry.RetriesWithFallback < 0)
        {
            errors.Add("Retry:RetriesWithFallback must not be negative (0 — fail over immediately when there is a healthy fallback model).");
        }

        if (options.Retry.MaxRetryAfterSecondsWithFallback < 0)
        {
            errors.Add("Retry:MaxRetryAfterSecondsWithFallback must not be negative (0 — do not wait when there is a healthy fallback model).");
        }

        if (options.Retry.BaseDelayMs < 0 || options.Retry.MaxDelayMs < 0)
        {
            errors.Add("Retry:BaseDelayMs and Retry:MaxDelayMs must not be negative (0 — retry without waiting).");
        }

        if (options.Failover.BreakAfterFailures < 1)
        {
            errors.Add("Failover:BreakAfterFailures must be at least 1.");
        }

        if (options.Failover.BreakSeconds < 0 || options.Failover.MaxBreakSeconds < 0)
        {
            errors.Add("Failover:BreakSeconds and Failover:MaxBreakSeconds must not be negative (0 — do not skip a failing model).");
        }

        if (options.Failover.HedgeAfterSeconds is < 0 or double.NaN)
        {
            errors.Add("Failover:HedgeAfterSeconds must not be negative (empty or 0 — no hedging).");
        }

        if (options.Retry.MaxRetries < 0)
        {
            errors.Add("Retry:MaxRetries must not be negative (0 — no retries).");
        }

        if (options.Retry.MaxRetryAfterSeconds < 0)
        {
            errors.Add("Retry:MaxRetryAfterSeconds must not be negative (0 — do not retry when the provider asks to wait).");
        }
        else if (options.Retry.MaxRetryAfterSeconds > TimerLimits.MaxSeconds)
        {
            errors.Add($"Retry:MaxRetryAfterSeconds must be at most {TimerLimits.MaxSeconds}.");
        }

        if (options.Failover.HedgeAfterSeconds is > TimerLimits.MaxSeconds)
        {
            errors.Add($"Failover:HedgeAfterSeconds must be at most {TimerLimits.MaxSeconds}.");
        }

        if (options.Tools.MaxRounds < 1)
        {
            errors.Add("Tools:MaxRounds must be ≥ 1.");
        }

        // Residency and sensitive data: an invalid region is a structure error (always); a violated requirement depends on the compliance
        // mode (strict: an error; lenient: a warning in the options validator, outside this list).
        ZiarnoCompliance.StructureErrors(options, errors);
        var resolution = compliance ?? ZiarnoCompliance.Resolution.StrictDefault;
        errors.AddRange(ZiarnoCompliance.Violations(options).Where(resolution.Blocks).Select(v => v.Message));

        return errors;
    }

    /// <summary>
    /// Conversation compaction; errors stop startup. The summarizing task must exist, must not be the same task and must not compact itself
    /// (summarizing summaries in a loop), and the thresholds must allow at least one step before the threshold. A sensitive task requires a
    /// sensitive summarizing task (checked here, always). Whether the summarizing task's models are local is checked by compliance as that
    /// task's own <c>Sensitive</c>, and the residency of the conversation task is checked by compliance at the conversation task.
    /// </summary>
    private static void CheckCompaction(List<string> errors, ZiarnoOptions options, string name, TaskOptions task, CompactionOptions compaction)
    {
        var path = $"Tasks:{name}:Compaction";
        if (string.IsNullOrWhiteSpace(compaction.SummaryTask))
        {
            errors.Add($"{path}: SummaryTask is missing (a chat task with a cheap model that writes the summaries).");
        }
        else if (!options.Tasks.TryGetValue(compaction.SummaryTask, out var summaryTask))
        {
            errors.Add($"{path}: SummaryTask '{compaction.SummaryTask}' does not exist in Tasks.");
        }
        else if (string.Equals(compaction.SummaryTask, name, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{path}: SummaryTask must not be the same task — use a separate task with a cheap model.");
        }
        else
        {
            if (summaryTask.Compaction is not null)
            {
                errors.Add($"{path}: summarizing task '{compaction.SummaryTask}' has Compaction itself — summaries cannot be compacted.");
            }

            if (task.Sensitive && !summaryTask.Sensitive)
            {
                // The content of a sensitive conversation goes into the summary, so the summarizing task must also keep the data on own hardware.
                errors.Add($"{path}: the task is sensitive (Sensitive) — summarizing task '{compaction.SummaryTask}' must also have Sensitive: true.");
            }
        }

        if (compaction.ThresholdTokens <= 0)
        {
            errors.Add($"{path}: ThresholdTokens must be positive (estimated tokens of the whole request above which compaction starts).");
            return;
        }

        if (compaction.KeepRecentTokens is < 0)
        {
            errors.Add($"{path}: KeepRecentTokens must not be negative.");
        }

        if (compaction.StepTokens is <= 0)
        {
            errors.Add($"{path}: StepTokens must be positive.");
        }

        if (!Enum.IsDefined(compaction.Mode))
        {
            errors.Add($"{path}: Mode — allowed values are Background and Inline.");
        }

        if (compaction.HardLimitTokens is { } hardLimit && hardLimit <= compaction.ThresholdTokens)
        {
            errors.Add($"{path}: HardLimitTokens ({hardLimit}) must be greater than ThresholdTokens ({compaction.ThresholdTokens}) — it is a safety limit above the threshold.");
        }

        if (compaction.MaxSummaryTokens is <= 0)
        {
            errors.Add($"{path}: MaxSummaryTokens must be positive (omit it for the summarizing task's limit).");
        }

        var keep = compaction.KeepRecentTokens ?? compaction.ThresholdTokens / 4;
        var step = compaction.StepTokens ?? Math.Max(1, compaction.ThresholdTokens / 4);
        if (keep >= 0 && step > 0 && (long)keep + step > compaction.ThresholdTokens)
        {
            errors.Add($"{path}: ThresholdTokens ({compaction.ThresholdTokens}) must be ≥ KeepRecentTokens ({keep}) + StepTokens ({step}) — " +
                "otherwise the first compaction would have nothing to summarize.");
        }
    }

    // Values from the OpenAI documentation (text.verbosity; reasoning.context). Values from code (ChatOptions) are sent unchecked, so that a
    // new API value does not wait for a library release; configuration is checked, because a typo there means a 400 on every call.
    private static readonly HashSet<string> Verbosities = new(["low", "medium", "high"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ReasoningContexts = new(["auto", "all_turns", "current_turn"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Speeds = new(["standard", "fast"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Providers referenced by models or embeddings.</summary>
    internal static HashSet<string> ReferencedProviders(ZiarnoOptions options) =>
        new(options.Models.Values.Select(m => m.Provider).Concat(options.Embeddings.Values.Select(e => e.Provider)), StringComparer.OrdinalIgnoreCase);

    private static ModelRoute BuildModelRoute(
        ZiarnoOptions options,
        string taskName,
        string alias,
        TaskOptions task,
        Dictionary<string, ModelPricing?> pricing,
        List<string> warnings)
    {
        var model = options.Models[alias];
        var provider = options.Providers[model.Provider];
        var rawReasoning = (task.Reasoning ?? model.Reasoning)?.Trim();
        var rawMinReasoning = model.MinReasoning?.Trim();
        ReasoningLevels.TryParse(rawReasoning, out var reasoning);
        ReasoningLevels.TryParse(rawMinReasoning, out var minReasoning);
        var isMaxEffort = string.Equals(rawReasoning, "max", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawMinReasoning, "max", StringComparison.OrdinalIgnoreCase);
        var effectiveModel = MapRetired(options, model.Model, warnings);
        var resolvedPricing = pricing.TryGetValue(alias, out var cached)
            ? cached
            : ResolvePricing(options, model, effectiveModel);
        return new ModelRoute(
            alias,
            model.Provider,
            provider.Type,
            effectiveModel,
            reasoning,
            minReasoning,
            task.MaxOutputTokens ?? model.MaxOutputTokens,
            task.Temperature,
            task.Instructions,
            model.Local,
            resolvedPricing)
        {
            LiteLlmPin = model.LiteLlmPin is { } pin
                ? new LiteLlmPinnedRequest(pin, task.LiteLlmApproval, effectiveModel, taskName, LiteLlmPinnedRequest.Origin(provider.Endpoint)!)
                : null,
            Verbosity = task.Verbosity?.Trim().ToLowerInvariant(),
            ReasoningContext = task.ReasoningContext?.Trim().ToLowerInvariant(),
            Effort = isMaxEffort ? "max" : null,
            MinEffort = string.Equals(rawMinReasoning, "max", StringComparison.OrdinalIgnoreCase) ? "max" : null,
            Speed = (task.Speed ?? model.Speed)?.Trim().ToLowerInvariant(),
            StrictTools = task.StrictTools,
            PromptCacheTtl = string.IsNullOrWhiteSpace(task.PromptCacheTtl) ? null : task.PromptCacheTtl.Trim().ToLowerInvariant(),
            CacheConversationPrefix = task.CacheConversationPrefix,
        };
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static ModelPricing? ResolvePricing(ZiarnoOptions options, ModelOptions model, string effectiveModelId)
    {
        if (model.Pricing is not null)
        {
            return model.Pricing;
        }

        if (!options.UseKnownPricing || model.Local)
        {
            return null;
        }

        if (!options.Providers.TryGetValue(model.Provider, out var provider))
        {
            return null;
        }

        var residency = EffectivePricingResidency(provider, model.Residency);
        return KnownModelPricing.TryGet(provider.Type, effectiveModelId, residency, out var entry)
            ? entry.Pricing
            : null;
    }

    internal static ModelPricing? ResolveEmbeddingPricing(ZiarnoOptions options, EmbeddingModelOptions embedding, string effectiveModelId)
    {
        if (embedding.Pricing is not null)
        {
            return embedding.Pricing;
        }

        if (!options.UseKnownPricing || embedding.Local)
        {
            return null;
        }

        if (!options.Providers.TryGetValue(embedding.Provider, out var provider))
        {
            return null;
        }

        var residency = EffectivePricingResidency(provider, embedding.Residency);
        return KnownModelPricing.TryGet(provider.Type, effectiveModelId, residency, out var entry)
            ? entry.Pricing
            : null;
    }

    /// <summary>
    /// For a Vertex provider with a regional <c>Settings:Location</c> (other than <c>global</c>), returns that location as the residency even
    /// when <c>ModelOptions.Residency</c> is empty, so that global pricing is not applied to a regional endpoint; the same for a regional
    /// OpenAI host.
    /// </summary>
    internal static string? EffectivePricingResidency(ProviderOptions provider, string? declaredResidency)
    {
        if (!string.IsNullOrWhiteSpace(declaredResidency))
        {
            return declaredResidency;
        }

        if (string.Equals(provider.Type, "Vertex", StringComparison.OrdinalIgnoreCase)
            && provider.Settings.TryGetValue("Location", out var location)
            && !string.IsNullOrWhiteSpace(location)
            && !string.Equals(location.Trim(), "global", StringComparison.OrdinalIgnoreCase))
        {
            return location.Trim();
        }

        // eu.api.openai.com, us.api.openai.com: data residency costs more than the global price.
        if (string.Equals(provider.Type, "OpenAI", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint)
            && endpoint.Host.EndsWith(".api.openai.com", StringComparison.OrdinalIgnoreCase))
        {
            return endpoint.Host[..^".api.openai.com".Length];
        }

        return null;
    }

    /// <summary>End of the package name, and of its <c>Add…</c> method, that has this provider type; null for a type outside Ziarno.</summary>
    private static string? PackageOf(string type) => type.Trim().ToLowerInvariant() switch
    {
        "openai" or "azureopenai" or "openaicompatible" or "azurespeech" => "OpenAI",
        "anthropic" => "Anthropic",
        "vertex" or "geminiapi" => "Google",
        "ollama" or "whispercpp" or "piper" => "Ollama",
        _ => null,
    };

    internal static string MapRetired(ZiarnoOptions options, string model, List<string> warnings)
    {
        if (options.RetiredModels.TryGetValue(model, out var successor) && !string.IsNullOrWhiteSpace(successor))
        {
            warnings.Add($"Model '{model}' is retired — using '{successor}' (Ziarno:RetiredModels). Update the configuration.");
            return successor;
        }

        return model;
    }

    private static void CheckReasoning(List<string> errors, string path, string? value)
    {
        if (value is not null && !ReasoningLevels.TryParse(value, out _))
        {
            errors.Add($"{path}: unknown level '{value}' (allowed: none, low, medium, high, xhigh, max).");
        }
    }

    private static void CheckSpeed(List<string> errors, string path, string? value)
    {
        if (value is not null && !Speeds.Contains(value.Trim()))
        {
            errors.Add($"{path}: unknown speed mode '{value}' (allowed: standard, fast).");
        }
    }

    private static void CheckPromptCacheTtl(List<string> errors, string path, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        if (!string.Equals(trimmed, "5m", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "1h", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{path}: unknown cache time to live '{value}' (allowed: 5m, 1h, off).");
        }
    }
}

/// <summary>Maps reasoning levels from configuration (text) to <see cref="ReasoningEffort"/>.</summary>
public static class ReasoningLevels
{
    public static bool TryParse(string? value, out ReasoningEffort? effort)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "":
                effort = null;
                return true;
            case "none" or "minimal":
                effort = ReasoningEffort.None;
                return true;
            case "low":
                effort = ReasoningEffort.Low;
                return true;
            case "medium":
                effort = ReasoningEffort.Medium;
                return true;
            case "high":
                effort = ReasoningEffort.High;
                return true;
            case "xhigh" or "extrahigh" or "extra-high" or "max":
                effort = ReasoningEffort.ExtraHigh;
                return true;
            default:
                effort = null;
                return false;
        }
    }

    /// <summary>Level name in the OpenAI/Azure API convention (<c>xhigh</c> instead of <c>ExtraHigh</c>).</summary>
    public static string ToApiString(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.None => "none",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => "medium",
    };
}

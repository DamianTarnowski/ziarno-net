using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ziarno.Audit;
using Ziarno.Batch;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>
/// Entry point: a chat client for a task from configuration. The returned <see cref="IChatClient"/> already includes the tool loop,
/// retries, failover to fallback models, OpenTelemetry traces and cost accounting; from there it is the regular
/// Microsoft.Extensions.AI API (<c>GetResponseAsync</c>, <c>GetResponseAsync&lt;T&gt;</c>, <c>GetStreamingResponseAsync</c>).
/// <para>The clients are shared by all callers and live as long as the container. Disposing one is allowed and does nothing.</para>
/// </summary>
public interface IZiarno
{
    /// <summary>Client for a task from <c>Ziarno:Tasks</c>. An unknown task throws (a typo must not send data somewhere else).</summary>
    IChatClient Chat(string task = ZiarnoKeys.DefaultTask);

    /// <summary>Client for a specific model from <c>Ziarno:Models</c>, without fallback models; for experiments and comparisons.</summary>
    IChatClient ChatModel(string modelAlias);

    /// <summary>Embedding generator from <c>Ziarno:Embeddings</c>.</summary>
    IEmbeddingGenerator<string, Embedding<float>> Embeddings(string name = ZiarnoKeys.DefaultEmbeddings);

    /// <summary>Where a task goes (primary model, fallbacks, settings); for diagnostics and settings screens.</summary>
    TaskRoute Route(string task);

    /// <summary>
    /// Task route without an exception for an unknown task: <c>true</c> and the route when the task is in <c>Ziarno:Tasks</c>
    /// (letter case handled as in <see cref="Route"/>), <c>false</c> and null when it is not. Invalid configuration does not give <c>false</c>:
    /// it stops startup or resolving <see cref="IZiarno"/> (deferred validation). The default implementation (for custom implementations of the
    /// interface, for example in application tests) looks the task up in <see cref="Tasks"/> ignoring letter case and calls <see cref="Route"/> with the
    /// name from that list; the Ziarno implementation checks the catalog directly.
    /// </summary>
    bool TryRoute(string task, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(task);
        foreach (var name in Tasks)
        {
            if (string.Equals(name, task, StringComparison.OrdinalIgnoreCase))
            {
                route = Route(name);
                return true;
            }
        }

        route = null;
        return false;
    }

    /// <summary>
    /// Diagnostic, metadata-only description of the effective routing of a task after merging the settings of the task, models, providers and
    /// global options (timeouts, retries, hedging, circuit breaker, tool bounds, compaction, compliance).
    /// Contains no secrets or prompt content and makes no network calls.
    /// </summary>
    EffectiveTaskRoute DescribeRoute(string task) => EffectiveTaskRoute.FromTaskRoute(Route(task), ModelStatuses(), Compliance);

    /// <summary>
    /// Public, AOT-safe capability profile of a chat model from <c>Ziarno:Models</c> (after applying
    /// <c>RetiredModels</c> and provider settings). <see langword="null"/> when the model's provider does not support chat
    /// or does not expose a capability profile. An unknown alias throws (without an exception: <see cref="TryGetModelCapabilities"/>).
    /// </summary>
    ModelCapabilityProfile? GetModelCapabilities(string modelAlias)
    {
        ArgumentNullException.ThrowIfNull(modelAlias);
        return ModelStatuses().Any(status => string.Equals(status.Model, modelAlias, StringComparison.OrdinalIgnoreCase))
            ? null
            : throw new InvalidOperationException($"Ziarno: there is no model '{modelAlias}' in the configuration (Ziarno:Models).");
    }

    /// <summary>
    /// Public capability profile of a chat model from <c>Ziarno:Models</c> without an exception for an unknown alias.
    /// Returns <see langword="false"/> when the alias does not exist or the model or provider does not expose a chat profile;
    /// configuration and provider errors are not suppressed.
    /// </summary>
    bool TryGetModelCapabilities(string modelAlias, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModelCapabilityProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(modelAlias);
        foreach (var status in ModelStatuses())
        {
            if (string.Equals(status.Model, modelAlias, StringComparison.OrdinalIgnoreCase))
            {
                profile = GetModelCapabilities(status.Model);
                return profile is not null;
            }
        }

        profile = null;
        return false;
    }

    /// <summary>
    /// State of every configured model according to the circuit breaker: healthy, failing, or skipped until a given time, with the last error.
    /// For an admin screen or a health check (for example, disabled billing at a provider is visible at once, not only in logs).
    /// Embedding generators come at the end of the list as "embeddings:name" and are only healthy or failing (they have no fallbacks).
    /// A model or generator of a provider without credentials when <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = false is
    /// not configured (<see cref="ModelState.NotConfigured"/>).
    /// </summary>
    IReadOnlyList<ModelStatus> ModelStatuses();

    IReadOnlyCollection<string> Tasks { get; }

    /// <summary>Voice tasks from <c>Ziarno:Realtime:Tasks</c> (for <c>CheckAsync</c> and dashboards).</summary>
    IReadOnlyCollection<string> RealtimeTasks => [];

    /// <summary>Speech synthesis tasks from <c>Ziarno:Speech:TextToSpeech</c>.</summary>
    IReadOnlyCollection<string> TextToSpeechTasks => [];

    /// <summary>Transcription tasks from <c>Ziarno:Speech:SpeechToText</c>.</summary>
    IReadOnlyCollection<string> SpeechToTextTasks => [];

    /// <summary>Image tasks from <c>Ziarno:Images:Tasks</c> (for <c>CheckAsync</c> and dashboards).</summary>
    IReadOnlyCollection<string> ImageTasks => [];

    /// <summary>Video tasks from <c>Ziarno:Video:Tasks</c> (for <c>CheckAsync</c> and dashboards).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    IReadOnlyCollection<string> VideoTasks => [];

    /// <summary>
    /// Compliance mode after startup and the requirement violations (data residency, <c>Sensitive</c>) tolerated in relaxed mode;
    /// for dashboards. <c>CheckAsync</c> and the health check show them on their own.
    /// </summary>
    ComplianceReport Compliance => ComplianceReport.StrictDefault;

    /// <summary>
    /// Client of realtime voice sessions for a task from <c>Ziarno:Realtime:Tasks</c>: a regular <see cref="IRealtimeClient"/>
    /// from Microsoft.Extensions.AI. Call <c>CreateSessionAsync</c>, then send audio with <c>SendAsync</c> and read responses from
    /// <c>GetStreamingResponseAsync</c>. Task configuration is merged with options from code (model, voice and limits from configuration;
    /// task instructions before instructions from code; tools from code). Failover to fallback models applies when the session is created. Within
    /// a session there is a tool loop (<see cref="AIFunction"/>, also from <see cref="Tools.Toolbox"/>), usage records with the cost of every
    /// response and transcription, session time and cost limits, and the tenant budget. An unknown task throws.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    IRealtimeClient Realtime(string task);

    /// <summary>Where a voice task goes (models in order, transcription, limits); for diagnostics and settings screens.</summary>
    RealtimeTaskRoute RealtimeRoute(string task);

    /// <summary>
    /// A voice conversation in which the browser connects to the provider directly: an ephemeral token with the task configuration, SDP
    /// exchange on the server, a sideband channel (tools, cost and limits on the server side), and execution of tool calls sent back by the
    /// browser. An unknown task throws.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    IZiarnoRealtimeBrowser RealtimeBrowser(string task);

    /// <summary>
    /// Batches through the provider's Batch API at half price, on the task's primary model: submitting a list of requests, a durable
    /// identifier to store, status, results as <see cref="ChatResponse"/> per identifier, and cancellation. An unknown task throws;
    /// a primary model from a provider without a Batch API (Vertex, Ollama, Azure without a Batch deployment) throws
    /// <see cref="NotSupportedException"/> with the reason.
    /// </summary>
    IZiarnoBatch Batch(string task = ZiarnoKeys.DefaultTask);

    /// <summary>
    /// Speech synthesis for a task from <c>Ziarno:Speech:TextToSpeech</c>: a regular <see cref="ITextToSpeechClient"/> from
    /// Microsoft.Extensions.AI. A character's voice comes from the task's cast (the same character keeps its assigned voice with every provider, also after
    /// failover). Dialogs go through <c>GetDialogAudioAsync</c> or <see cref="ZiarnoTextToSpeechOptions.Turns"/> (natively in Azure
    /// SSML and Gemini, otherwise line by line, joined losslessly). Includes failover of the whole recording, retries, a timeout, cost
    /// (tokens, characters) and budget. An unknown task throws.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    ITextToSpeechClient TextToSpeech(string task);

    /// <summary>
    /// Transcription for a task from <c>Ziarno:Speech:SpeechToText</c>: a regular <see cref="ISpeechToTextClient"/> with failover,
    /// retries, cost from tokens or audio duration, and budget. An unknown task throws.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    ISpeechToTextClient SpeechToText(string task);

    /// <summary>Where a speech synthesis task goes (models in order, cast); for diagnostics and settings screens.</summary>
    TextToSpeechTaskRoute TextToSpeechRoute(string task);

    /// <summary>Where a transcription task goes.</summary>
    SpeechToTextTaskRoute SpeechToTextRoute(string task);

    /// <summary>
    /// Moderation classifier from <c>Ziarno:Models</c>, for example OpenAI <c>omni-moderation-latest</c> (free of charge): scores 0–1 per
    /// provider category, several texts in one request, a usage record with <c>Operation = "moderation"</c>. A cascading moderation
    /// component can use it as its fast stage; call it directly for custom rules. An unknown alias, or a provider without
    /// moderation (Azure, Vertex, Anthropic, Ollama), throws.
    /// </summary>
    IZiarnoModerationModel ModerationModel(string modelAlias) =>
        throw new NotSupportedException("This IZiarno implementation has no moderation classifiers.");

    /// <summary>
    /// Image generation and editing for a task from <c>Ziarno:Images:Tasks</c>: a regular <see cref="IImageGenerator"/> from
    /// Microsoft.Extensions.AI (<c>GenerateImagesAsync</c>, <c>EditImageAsync</c>). Size, aspect ratio, quality and format come from the task
    /// (code overrides them with <see cref="ZiarnoImageGenerationOptions"/>). Includes failover of the whole request, retries, a timeout, cost
    /// (image tokens) and budget; get the model alias and cost with <c>response.GetModelAlias()</c> and <c>response.GetCost()</c>. An unknown
    /// task throws.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    IImageGenerator Images(string task);

    /// <summary>Where an image task goes (models in order, settings); for diagnostics and settings screens.</summary>
    ImageTaskRoute ImagesRoute(string task);

    /// <summary>
    /// Video generation for a task from <c>Ziarno:Video:Tasks</c>: long-running operations with a durable handle (<c>zv1:…</c>),
    /// durable budget reservations, failover of the whole request, cost per second or from tokens, and marking of AI-generated content.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    IZiarnoVideoGenerator Video(string task) =>
        throw new NotSupportedException("This IZiarno implementation does not support video generation.");

    /// <summary>Where a video task goes (models in order, settings); for diagnostics and checks.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    VideoTaskRoute VideoRoute(string task) =>
        throw new NotSupportedException("This IZiarno implementation does not support video generation.");

    /// <summary>
    /// Compaction of a task from <c>Tasks:{task}:Compaction</c> as a Microsoft.Extensions.AI <see cref="IChatReducer"/>, for a custom
    /// pipeline or to preview the compacted request. <c>Chat(task)</c> compacts on its own, without the reducer. A task without
    /// <c>Compaction</c>, or an unknown one, throws.
    /// </summary>
    Compaction.ZiarnoChatReducer ChatReducer(string task) =>
        throw new NotSupportedException("This IZiarno implementation has no conversation compaction.");

    /// <summary>
    /// Token counter of the task's primary model, including the task instructions as in chat: a fast local estimate
    /// (<c>Estimate</c>) and an exact count from the provider's free endpoint (<c>CountAsync</c>; without an endpoint, an estimate with
    /// <c>Exact = false</c>). An unknown task throws.
    /// </summary>
    Tokens.IZiarnoTokenCounter Tokens(string task = ZiarnoKeys.DefaultTask) =>
        throw new NotSupportedException("This IZiarno implementation has no token counter.");

    /// <summary>Token counter of a model from <c>Ziarno:Models</c>, without task instructions. An unknown alias throws.</summary>
    Tokens.IZiarnoTokenCounter ModelTokens(string modelAlias) =>
        throw new NotSupportedException("This IZiarno implementation has no token counter.");
}

internal sealed partial class ZiarnoClient : IZiarno, IDisposable
{
    private readonly ZiarnoCatalog _catalog;
    private readonly Dictionary<string, IZiarnoProvider> _providerTypes;
    private readonly IServiceProvider _services;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly UsageReporter _reporter;
    private readonly ModelHealth _health;
    private readonly Budgets.ILlmBudget? _budget;
    private readonly Budgets.BudgetSubject? _defaultPayer;
    private readonly bool _requirePayer;
    private readonly bool _requirePricing;

    // Providers without credentials when FailOnMissingCredentials = false: name → description of what is missing. Empty when true, because
    // missing credentials then stopped startup during validation.
    private readonly Dictionary<string, string> _missingCredentials;
    private readonly ProviderClientCache _providerClients = new();
    // Each one registers a trace source and a meter in the process, and they stay there until it is disposed.
    private readonly List<IDisposable> _telemetryClients = [];
    private readonly Lock _telemetryGate = new();
    private bool _disposed;
    private readonly ConcurrentDictionary<string, IChatClient> _pipelines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _pinnedTaskAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IEmbeddingGenerator<string, Embedding<float>>> _embeddings =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IRealtimeClient> _realtime = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IZiarnoRealtimeBrowser> _realtimeBrowsers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IZiarnoBatch> _batches = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ITextToSpeechClient> _textToSpeech = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ISpeechToTextClient> _speechToText = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IZiarnoModerationModel> _moderationModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IImageGenerator> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IZiarnoVideoGenerator> _videos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Video.VideoResultCache _videoResults;   // one allowance for all video tasks
    private readonly ConcurrentDictionary<string, Compaction.ChatCompactor> _compactors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<Compaction.ICompactionStore> _compactionStore;
    private readonly TimeProvider _time;
    private readonly ZiarnoCompliance.Resolution _compliance;

    public ZiarnoClient(
        IOptions<ZiarnoOptions> options,
        IEnumerable<IZiarnoProvider> providers,
        IEnumerable<ILlmUsageSink> sinks,
        IServiceProvider services,
        ILoggerFactory loggerFactory,
        TimeProvider time)
    {
        if (options.Value.Transport.LiteLlmOnlyEndpoint is not null && services.GetService(typeof(LiteLlmOnlyRegistry)) is null)
            throw LiteLlmOnlyPolicy.Refused("Creating a client without AddZiarno registration");

        (services.GetService(typeof(Microsoft.Extensions.DependencyInjection.ProviderPolicySource)) as Microsoft.Extensions.DependencyInjection.ProviderPolicySource)?.Pin(options.Value);

        // Before the catalog: it copies the default empty turn nudge, whose text depends on the language.
        if (options.Value.Language is { } language)
        {
            ZiarnoTexts.Language = language;
        }

        if (options.Value.AuditSchema is { } auditSchema)
        {
            Audit.AiAuditSchema.Version = auditSchema;
        }

        _providerTypes = new Dictionary<string, IZiarnoProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            foreach (var type in provider.Types)
            {
                _providerTypes[type] = provider;
            }
        }

        // The same compliance mode as in the options validator: in relaxed mode violations do not stop the catalog from being built.
        _compliance = ZiarnoCompliance.Resolve(
            options.Value.Compliance, services.GetService(typeof(Microsoft.Extensions.Hosting.IHostEnvironment)) as Microsoft.Extensions.Hosting.IHostEnvironment);
        _catalog = ZiarnoCatalog.Build(options.Value, _providerTypes.Keys, _compliance);
        Compliance = new ComplianceReport(
            _compliance.Mode, _compliance.Source, [.. ZiarnoCompliance.Violations(options.Value).Where(v => !_compliance.Blocks(v))]);
        _time = time;
        _videoResults = new Video.VideoResultCache(
            options.Value.Video.ResultCacheMegabytes * 1024L * 1024L, TimeSpan.FromMinutes(options.Value.Video.ResultCacheMinutes), time);
        _services = services;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger("Ziarno");
        _health = new ModelHealth(options.Value.Failover, time);
        _budget = services.GetService(typeof(Budgets.ILlmBudget)) as Budgets.ILlmBudget;
        var budgetOptions = Budgets.BudgetOptionsSource.Get(services);
        _defaultPayer = budgetOptions?.DefaultSubject;
        _requirePayer = budgetOptions?.RequireSubject ?? false;
        _requirePricing = budgetOptions?.RequirePricing ?? false;

        // Records use the budget's default payer when the call does not specify one, so the budget and per-tenant usage totals agree.
        _reporter = new UsageReporter(_catalog, sinks, time, _logger, _defaultPayer, _catalog.Options.Telemetry,
            services.GetService(typeof(Audit.AiAuditEmitter)) as Audit.AiAuditEmitter);

        // Store of compaction summaries: from DI (AddZiarno registers an in-memory store, which another implementation can replace), or, in an IZiarno
        // built without DI, its own in-memory store.
        _compactionStore = new(() => services.GetService(typeof(Compaction.ICompactionStore)) as Compaction.ICompactionStore
            ?? new Compaction.InMemoryCompactionStore());
        _missingCredentials = ProviderCredentials.Missing(options.Value, [.. providers.Distinct()]);
        foreach (var (alias, model) in _catalog.Options.Models)
        {
            if (_missingCredentials.TryGetValue(model.Provider, out var reason))
            {
                _health.MarkNotConfigured(alias, NotConfiguredError.Create(model.Provider, model.Model, reason));
            }
        }

        foreach (var (name, embeddings) in _catalog.Options.Embeddings)
        {
            if (_missingCredentials.TryGetValue(embeddings.Provider, out var reason))
            {
                _health.MarkNotConfigured(EmbeddingsPrefix + name, NotConfiguredError.Create(embeddings.Provider, embeddings.Model, reason));
            }
        }

        var imageWarnings = ImageCatalog.Warnings(_catalog.Options, provider =>
            _catalog.Options.Providers.TryGetValue(provider, out var options) && _providerTypes.TryGetValue(options.Type, out var plugin)
                ? plugin.ImageCapabilities(options)
                : null);
        foreach (var warning in _catalog.Warnings.Concat(SpeechCatalog.CastWarnings(_catalog.Options)).Concat(imageWarnings)
                     .Concat(ModelRetirements.Warnings(_catalog.Options, _time.GetUtcNow()))
                     .Concat(PricingDrift.Warnings(_catalog.Options, _time.GetUtcNow()))
                     .Concat(((IEnumerable<Microsoft.Extensions.DependencyInjection.BoundConfiguration>?)services.GetService(
                         typeof(IEnumerable<Microsoft.Extensions.DependencyInjection.BoundConfiguration>)) ?? []).SelectMany(static c => c.Warnings())))
        {
            LogConfigWarning(_logger, warning);
        }
    }

    public IReadOnlyCollection<string> Tasks => _catalog.TaskNames;

    public IReadOnlyCollection<string> RealtimeTasks => _catalog.Options.Realtime.Tasks.Keys;

    public IReadOnlyCollection<string> TextToSpeechTasks => _catalog.Options.Speech.TextToSpeech.Keys;

    public IReadOnlyCollection<string> SpeechToTextTasks => _catalog.Options.Speech.SpeechToText.Keys;

    public IReadOnlyCollection<string> ImageTasks => _catalog.Options.Images.Tasks.Keys;

    public IReadOnlyCollection<string> VideoTasks => _catalog.Options.Video.Tasks.Keys;

    public ComplianceReport Compliance { get; }

    public IReadOnlyList<ModelStatus> ModelStatuses() => _health.Snapshot(
        [.. _catalog.Options.Models.Keys.Order(StringComparer.Ordinal), .. _catalog.Options.Embeddings.Keys.Order(StringComparer.Ordinal).Select(k => EmbeddingsPrefix + k)]);

    private const string EmbeddingsPrefix = "embeddings:";

    public TaskRoute Route(string task) => _catalog.GetTask(task);

    public bool TryRoute(string task, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(task);
        return _catalog.TryGetTask(task, out route);
    }

    public EffectiveTaskRoute DescribeRoute(string task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var route = WithEffectiveHedging(_catalog.GetTask(task));
        var statuses = _health.Snapshot([.. route.Candidates.Select(c => c.ModelAlias).Distinct(StringComparer.OrdinalIgnoreCase)]);
        var selectorRegistered = (_services.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceProviderIsService))
            as Microsoft.Extensions.DependencyInjection.IServiceProviderIsService)?.IsService(typeof(Tools.IToolSelector));
        return EffectiveTaskRoute.FromCatalog(route, _catalog.Options, _compliance, statuses, selectorRegistered);
    }

    public ModelCapabilityProfile? GetModelCapabilities(string modelAlias)
    {
        ArgumentNullException.ThrowIfNull(modelAlias);
        if (!_catalog.Options.Models.TryGetValue(modelAlias, out var model))
        {
            var known = _catalog.Options.Models.Count == 0
                ? "(no models in configuration)"
                : string.Join(", ", _catalog.Options.Models.Keys.Order());
            throw new InvalidOperationException(
                $"Ziarno: model '{modelAlias}' is not in the configuration (Ziarno:Models). Available: {known}.");
        }

        var providerOptions = _catalog.Options.Providers[model.Provider];
        var provider = _providerTypes[providerOptions.Type];
        var effectiveModelId = ZiarnoCatalog.MapRetired(_catalog.Options, model.Model, []);
        return provider.GetChatModelCapabilities(providerOptions, effectiveModelId, _time.GetUtcNow());
    }

    public bool TryGetModelCapabilities(string modelAlias, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModelCapabilityProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(modelAlias);
        if (!_catalog.Options.Models.TryGetValue(modelAlias, out var model))
        {
            profile = null;
            return false;
        }

        var providerOptions = _catalog.Options.Providers[model.Provider];
        var provider = _providerTypes[providerOptions.Type];
        var effectiveModelId = ZiarnoCatalog.MapRetired(_catalog.Options, model.Model, []);
        profile = provider.GetChatModelCapabilities(providerOptions, effectiveModelId, _time.GetUtcNow());
        return profile is not null;
    }

    public RealtimeTaskRoute RealtimeRoute(string task) => RealtimeCatalog.Build(_catalog.Options, task);

    /// <summary>
    /// Layer order of a voice session (from the outside): the MEAI tool loop (<see cref="FunctionInvokingRealtimeClient"/>; its round
    /// counter covers the whole session, so there is no round limit and a conversation can have any number of calls) → the task client
    /// (failover at creation, costs, limits, budget, trace) → the provider.
    /// </summary>
    public IRealtimeClient Realtime(string task) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Realtime voice") : _realtime.GetOrAdd(task, key =>
        {
            var options = _catalog.Options;
            var route = RealtimeCatalog.Build(options, key, out var warnings);
            foreach (var warning in warnings)
            {
                LogConfigWarning(_logger, warning);
            }

            IRealtimeClient client = new ZiarnoRealtimeClient(
                route,
                candidate => _providerClients.Get(candidate.Provider, () =>
                    _providerTypes[options.Providers[candidate.Provider].Type].CreateRealtimeClient(
                        new ProviderContext(candidate.Provider, options.Providers[candidate.Provider], _services))),
                _health,
                _missingCredentials,
                _reporter,
                _budget,
                _defaultPayer,
                _requirePayer,
                TimeSpan.FromSeconds(options.Realtime.ConnectTimeoutSeconds),
                options.Telemetry,
                _time,
                _loggerFactory.CreateLogger("Ziarno.Realtime"));
            if (!options.Realtime.Tasks[key].InvokeTools) return client;
            var detailedErrors = options.Tools.DetailedErrors;

            return new FunctionInvokingRealtimeClient(client, new SpanErrorLoggerFactory(_loggerFactory), _services)
            {
                AllowConcurrentInvocation = options.Tools.Concurrent,
                IncludeDetailedErrors = detailedErrors,
                // For the MEAI loop the whole conversation is one request, so its limits would end a long conversation: after so many rounds, or at
                // the fourth failing tool call, whatever was said in between. Time, cost and turn limits of the session end it instead.
                MaximumIterationsPerRequest = int.MaxValue,
                MaximumConsecutiveErrorsPerRequest = int.MaxValue,

                FunctionInvoker = (context, cancellationToken) => RealtimeToolCalls.InvokeAsync(context, detailedErrors, cancellationToken),
            };
        });

    public IZiarnoRealtimeBrowser RealtimeBrowser(string task) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Realtime voice in the browser") : _realtimeBrowsers.GetOrAdd(task, key =>
        {
            var options = _catalog.Options;
            var route = RealtimeCatalog.Build(options, key);
            return new ZiarnoRealtimeBrowser(
                route,
                name => _providerTypes[options.Providers[name].Type].SupportsRealtimeBrowser(options.Providers[name]),
                name => _providerClients.Get(name, () =>
                    _providerTypes[options.Providers[name].Type].CreateRealtimeBrowserProvider(new ProviderContext(name, options.Providers[name], _services))),
                Realtime(key),
                _health,
                _missingCredentials,
                _budget,
                _defaultPayer,
                _requirePayer,
                TimeSpan.FromSeconds(options.Realtime.ConnectTimeoutSeconds),
                options.Tools.DetailedErrors,
                _loggerFactory.CreateLogger("Ziarno.Realtime"));
        });

    public IZiarnoBatch Batch(string task = ZiarnoKeys.DefaultTask) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Batch processing") : _batches.GetOrAdd(task, key =>
        {
            var route = _catalog.GetTask(key);
            ResolveBatchTarget(route.Primary.ModelAlias, route.Task);   // not supported or no credentials: fail now, not when submitting
            return new ZiarnoBatch(
                route,
                alias => ResolveBatchTarget(alias, key),
                _reporter,
                _budget,
                _defaultPayer,
                _requirePayer,
                _time,
                _loggerFactory.CreateLogger("Ziarno.Batch"),
                Estimator(route.Primary.ModelAlias));
        });

    /// <summary>A model from configuration (alias from the task or from a batch identifier) and its provider's Batch API.</summary>
    private BatchTarget ResolveBatchTarget(string alias, string task)
    {
        if (!_catalog.Options.Models.ContainsKey(alias))
        {
            throw new InvalidOperationException(
                $"Ziarno: the batch points to model '{alias}', which is no longer in the configuration (Ziarno:Models); restore the alias to get its status and results.");
        }

        var model = _catalog.ForModel(alias).Primary;
        if (model.LiteLlmPin is not null)
            throw LiteLlmCatalogEntry.Refused("A pinned LiteLLM deployment does not support submitting batches yet.");
        var options = _catalog.Options.Providers[model.Provider];
        var provider = _providerTypes[options.Type];
        if (provider.BatchUnsupportedReason(options) is { } reason)
        {
            throw new NotSupportedException(
                $"Ziarno: task '{task}', model '{alias}' ({model.Provider}): {reason}. The OpenAI and Anthropic providers have a Batch API; " +
                "point the batch task to a model from one of them.");
        }

        if (_missingCredentials.TryGetValue(model.Provider, out var missing))
        {
            throw NotConfiguredError.Create(model.Provider, model.ModelId, missing);
        }

        return new BatchTarget(model, _providerClients.Get(model.Provider, () =>
            provider.CreateBatchProvider(new ProviderContext(model.Provider, options, _services))));
    }

    public TextToSpeechTaskRoute TextToSpeechRoute(string task) => SpeechCatalog.BuildTextToSpeech(_catalog.Options, task, []);

    public SpeechToTextTaskRoute SpeechToTextRoute(string task) => SpeechCatalog.BuildSpeechToText(_catalog.Options, task, []);

    public ITextToSpeechClient TextToSpeech(string task) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Speech synthesis") : _textToSpeech.GetOrAdd(task, key =>
        {
            var options = _catalog.Options;
            var warnings = new List<string>();
            var route = SpeechCatalog.BuildTextToSpeech(options, key, warnings);
            warnings.Distinct().ToList().ForEach(w => LogConfigWarning(_logger, w));
            var timeout = route.Settings.TimeoutSeconds;
            return new Speech.ZiarnoTextToSpeechClient(
                route,
                model => _missingCredentials.TryGetValue(model.Provider, out var reason)
                    ? throw NotConfiguredError.Create(model.Provider, model.ModelId, reason)
                    // Task timeout: a separate provider client with a copy of the settings; other tasks share one.
                    : _providerClients.Get(model.Provider, timeout, null, () =>
                        _providerTypes[model.ProviderType].CreateTextToSpeechClient(SpeechContext(model.Provider, timeout))),
                model => _providerTypes[model.ProviderType].TextToSpeechCapabilities(options.Providers[model.Provider])
                    ?? throw new NotSupportedException($"Ziarno: provider '{model.Provider}' does not support speech synthesis."),
                SpeechRunner(key, "text-to-speech"),
                _time,
                _loggerFactory.CreateLogger("Ziarno.Speech"));
        });

    public ISpeechToTextClient SpeechToText(string task) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Speech transcription") : _speechToText.GetOrAdd(task, key =>
        {
            var warnings = new List<string>();
            var route = SpeechCatalog.BuildSpeechToText(_catalog.Options, key, warnings);
            warnings.Distinct().ToList().ForEach(w => LogConfigWarning(_logger, w));
            var timeout = route.Settings.TimeoutSeconds;
            return new Speech.ZiarnoSpeechToTextClient(
                route,
                model => _missingCredentials.TryGetValue(model.Provider, out var reason)
                    ? throw NotConfiguredError.Create(model.Provider, model.ModelId, reason)
                    : _providerClients.Get(model.Provider, timeout, null, () =>
                        _providerTypes[model.ProviderType].CreateSpeechToTextClient(SpeechContext(model.Provider, timeout))),
                SpeechRunner(key, "speech-to-text"),
                _time);
        });

    public ImageTaskRoute ImagesRoute(string task) => ImageCatalog.Build(_catalog.Options, task, []);

    public IImageGenerator Images(string task) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Image generation") : _images.GetOrAdd(task, key =>
        {
            var options = _catalog.Options;
            var warnings = new List<string>();
            var route = ImageCatalog.Build(options, key, warnings);
            warnings.Distinct().ToList().ForEach(w => LogConfigWarning(_logger, w));
            var timeout = route.Settings.TimeoutSeconds;
            return new Images.ZiarnoImageGenerator(
                route,
                model => _missingCredentials.TryGetValue(model.Provider, out var reason)
                    ? throw NotConfiguredError.Create(model.Provider, model.ModelId, reason)
                    // Task timeout: a separate provider generator with a copy of the settings; other tasks share one.
                    : _providerClients.Get(model.Provider, timeout, null, () =>
                        _providerTypes[model.ProviderType].CreateImageGenerator(SpeechContext(model.Provider, timeout))),
                model => _providerTypes[model.ProviderType].ImageCapabilities(options.Providers[model.Provider])
                    ?? throw new NotSupportedException($"Ziarno: provider '{model.Provider}' does not support images."),
                _health,
                _reporter,
                options.Retry,
                _budget,
                _defaultPayer,
                _requirePayer,
                options.Telemetry,
                _time,
                _loggerFactory.CreateLogger("Ziarno.Images"));
        });

    public VideoTaskRoute VideoRoute(string task) => VideoCatalog.Build(_catalog.Options, task, []);

    public IZiarnoVideoGenerator Video(string task) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("Video generation") : _videos.GetOrAdd(task, key =>
        {
            var options = _catalog.Options;
            var warnings = new List<string>();
            var route = VideoCatalog.Build(options, key, warnings);
            warnings.Distinct().ToList().ForEach(w => LogConfigWarning(_logger, w));
            return new Video.ZiarnoVideoGenerator(
                route,
                model => _missingCredentials.TryGetValue(model.Provider, out var reason)
                    ? throw NotConfiguredError.Create(model.Provider, model.ModelId, reason)
                    : _providerClients.Get(model.Provider, () =>
                        _providerTypes[model.ProviderType].CreateVideoProvider(new ProviderContext(model.Provider, options.Providers[model.Provider], _services))),
                model => _providerTypes[model.ProviderType].VideoCapabilities(options.Providers[model.Provider], model.ModelId)
                    ?? throw new NotSupportedException($"Ziarno: provider '{model.Provider}' does not support video generation."),
                TimeSpan.FromSeconds(options.Video.PollIntervalSeconds),
                TimeSpan.FromSeconds(options.Video.ReservationTtlSeconds),
                _health,
                _reporter,
                options.Retry,
                _budget,
                _defaultPayer,
                _requirePayer,
                options.Telemetry,
                _time,
                _loggerFactory.CreateLogger("Ziarno.Video"),
                _videoResults);
        });

    private ProviderContext SpeechContext(string provider, int? timeoutSeconds)
    {
        var options = _catalog.Options.Providers[provider];
        return new ProviderContext(provider, timeoutSeconds is null ? options : options.WithTimeouts(timeoutSeconds, timeoutSeconds), _services);
    }

    private Speech.SpeechRunner SpeechRunner(string task, string operation) => new(
        task, operation, _health, _reporter, _catalog.Options.Retry, _budget, _defaultPayer, _requirePayer, _catalog.Options.Telemetry, _time,
        _loggerFactory.CreateLogger("Ziarno.Speech"));

    public IZiarnoModerationModel ModerationModel(string modelAlias) =>
        LiteLlmOnlyActive ? throw LiteLlmOnlyPolicy.Refused("The moderation model endpoint") : _moderationModels.GetOrAdd(modelAlias, alias =>
        {
            if (!_catalog.Options.Models.ContainsKey(alias))
            {
                throw new InvalidOperationException($"Ziarno: unknown moderation model '{alias}' (not in Ziarno:Models).");
            }

            // As in ChatModel: the classifier is not part of a task route, so the application-wide residency requirement is checked here;
            // in strict mode a model outside the region will not receive texts.
            if (_compliance.Strict
                && ZiarnoCompliance.Required(null, _catalog.Options.Compliance.Residency) is { } required
                && !ZiarnoCompliance.Satisfies(_catalog.Options.Models[alias].Local, _catalog.Options.Models[alias].Residency, required))
            {
                throw new InvalidOperationException(
                    $"Ziarno: moderation model '{alias}' does not have the data residency '{required}' required by Compliance:Residency (Models:{alias}:Residency); " +
                    "it cannot be called in strict mode.");
            }

            var model = _catalog.ForModel(alias).Primary;
            var options = _catalog.Options.Providers[model.Provider];
            var provider = _providerTypes[options.Type];
            if (!provider.SupportsModeration(options))
            {
                throw new NotSupportedException(
                    $"Ziarno: model '{alias}' ({model.Provider}, type {options.Type}): the provider has no moderation classifier; " +
                    "moderation (omni-moderation-latest) is available from a provider of type OpenAI.");
            }

            return new ZiarnoModerationModel(
                model,
                _missingCredentials.TryGetValue(model.Provider, out var missing) ? NotConfiguredError.Create(model.Provider, model.ModelId, missing) : null,
                () => _providerClients.Get(model.Provider, () => provider.CreateModerationProvider(new ProviderContext(model.Provider, options, _services))),
                _reporter,
                _time);
        });

    public Compaction.ZiarnoChatReducer ChatReducer(string task)
    {
        var route = _catalog.GetTask(task);
        return route.Compaction is null
            ? throw new InvalidOperationException($"Ziarno: task '{task}' has no conversation compaction (Tasks:{task}:Compaction).")
            : new Compaction.ZiarnoChatReducer(Compactor(route));
    }

    /// <summary>One compactor per task: the pipeline and the reducer share summaries that are currently being computed.</summary>
    private Compaction.ChatCompactor Compactor(TaskRoute route) =>
        _compactors.GetOrAdd(route.Task, _ => new Compaction.ChatCompactor(
            route.Task,
            route.Compaction!,
            route.Primary.Instructions,
            SummaryConfiguration(_catalog.GetTask(route.Compaction!.SummaryTask)),
            () => Chat(route.Compaction!.SummaryTask),   // only at the first summary, so a pipeline is not built inside a pipeline
            () => _compactionStore.Value,
            _defaultPayer,
            _time,
            _loggerFactory.CreateLogger("Ziarno.Compaction"),
            answered => RetryAt(_catalog.GetTask(route.Compaction!.SummaryTask), answered)));

    /// <summary>
    /// From when failover will call a model that precedes <paramref name="answered"/> in the task and is now failing or skipped by the
    /// circuit breaker; null means that all earlier ones are healthy or have no credentials.
    /// </summary>
    private DateTimeOffset? RetryAt(TaskRoute route, string answered) =>
        _health.Snapshot(route.Candidates.Select(c => c.ModelAlias).TakeWhile(a => !string.Equals(a, answered, StringComparison.OrdinalIgnoreCase)))
            .Where(s => s.State is ModelState.Failing or ModelState.Skipped)
            .Min(s => (DateTimeOffset?)(s.SkippedUntil ?? _time.GetUtcNow()));

    /// <summary>
    /// Fingerprint of the summary task configuration for the summary key: models in order (alias, provider identifier,
    /// reasoning, output limit, temperature) and task instructions. A change to any of these gives new keys, so a different
    /// configuration does not use another one's summary.
    /// </summary>
    private static string SummaryConfiguration(TaskRoute summary) =>
        string.Join(";", summary.Candidates.Select(c => string.Join("|",
            c.ModelAlias, c.ModelId, c.Reasoning?.ToString() ?? "", c.MaxOutputTokens?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            c.Temperature?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", c.Instructions ?? "")));

    /// <summary>Disposal of the DI container: aborts background compaction work and disposes the telemetry clients and the clients created by the providers.</summary>
    public void Dispose()
    {
        foreach (var compactor in _compactors.Values)
        {
            compactor.Dispose();
        }

        List<IDisposable> traced;
        lock (_telemetryGate)
        {
            _disposed = true;
            traced = [.. _telemetryClients];
            _telemetryClients.Clear();
        }

        foreach (var client in traced)
        {
            client.Dispose();
        }

        _providerClients.Dispose();
    }

    /// <summary>Remembers a telemetry client for the disposal; one built while the library is being disposed ends at once.</summary>
    private void DisposeLater(IDisposable traced)
    {
        lock (_telemetryGate)
        {
            if (!_disposed)
            {
                _telemetryClients.Add(traced);
                return;
            }
        }

        traced.Dispose();
        throw new ObjectDisposedException(nameof(IZiarno));
    }

    public IChatClient Chat(string task = ZiarnoKeys.DefaultTask) =>
        _pipelines.GetOrAdd("task:" + task, _ =>
        {
            var route = _catalog.GetTask(task);
            return route.Primary.LiteLlmPin is not null
                ? new PinnedTaskChatClient(() => PinnedPipeline(route))
                : BuildPipeline(route);
        });

    private IChatClient PinnedPipeline(TaskRoute route)
    {
        ZiarnoOptions current;
        try
        {
            current = (_services.GetService(typeof(IOptionsMonitor<ZiarnoOptions>)) as IOptionsMonitor<ZiarnoOptions>)?.CurrentValue
                ?? _catalog.Options;
        }
        catch (OptionsValidationException)
        {
            throw LiteLlmCatalogEntry.Refused("The reloaded configuration of the pinned task must be approved again.");
        }
        var initial = _catalog.Options.Tasks[route.Task];
        if (!current.Tasks.TryGetValue(route.Task, out var updated) || updated.Instructions != initial.Instructions)
            throw LiteLlmCatalogEntry.Refused("The prompt changed or the configuration of the pinned task was removed.");

        var model = route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, updated.Model, StringComparison.OrdinalIgnoreCase));
        if (model?.LiteLlmPin is null || !current.Models.TryGetValue(model.ModelAlias, out var configured)
            || !current.Providers.TryGetValue(model.Provider, out var provider)
            || configured.Provider != model.Provider
            || configured.Model != _catalog.Options.Models[model.ModelAlias].Model
            || !model.LiteLlmPin.Matches(configured.LiteLlmPin, updated.LiteLlmApproval)
            || !SameConnection(provider, _catalog.Options.Providers[model.Provider]))
            throw LiteLlmCatalogEntry.Refused("A new model assignment must be approved for the task.");

        var previous = _pinnedTaskAliases.GetOrAdd(route.Task, route.Primary.ModelAlias);
        if (previous != model.ModelAlias && _pinnedTaskAliases.TryUpdate(route.Task, model.ModelAlias, previous))
            LogAliasChanged(_logger, route.Task, previous, model.ModelAlias);
        return _pipelines.GetOrAdd($"pin:{route.Task.Length}:{route.Task}:{model.ModelAlias}", _ =>
            BuildPipeline(route with { Candidates = [model], HedgeAfterSeconds = null }));
    }

    private static bool SameConnection(ProviderOptions left, ProviderOptions right) =>
        left.Endpoint == right.Endpoint && left.Type == right.Type && left.ApiKey == right.ApiKey
        && left.Settings.Count == right.Settings.Count && left.Settings.All(p => right.Settings.TryGetValue(p.Key, out var value) && p.Value == value);

    public IChatClient ChatModel(string modelAlias)
    {
        if (_catalog.Options.Models.TryGetValue(modelAlias, out var pinned) && pinned.LiteLlmPin is not null)
            throw LiteLlmCatalogEntry.Refused("A pinned LiteLLM model requires an approved task.");

        // Calling a model directly bypasses task routes, so the application-wide residency requirement is checked here; in strict mode
        // a model outside the region will not receive data even in an experiment.
        if (_compliance.Strict
            && ZiarnoCompliance.Required(null, _catalog.Options.Compliance.Residency) is { } required
            && _catalog.Options.Models.TryGetValue(modelAlias, out var model)
            && !ZiarnoCompliance.Satisfies(model.Local, model.Residency, required))
        {
            throw new InvalidOperationException(
                $"Ziarno: model '{modelAlias}' does not have the data residency '{required}' required by Compliance:Residency (Models:{modelAlias}:Residency); " +
                "it cannot be called directly in strict mode.");
        }

        return _pipelines.GetOrAdd("model:" + modelAlias, _ => BuildPipeline(_catalog.ForModel(modelAlias)));
    }

    public IEmbeddingGenerator<string, Embedding<float>> Embeddings(string name = ZiarnoKeys.DefaultEmbeddings) =>
        _embeddings.GetOrAdd(name, key =>
        {
            var route = _catalog.GetEmbeddings(key);
            if (_missingCredentials.TryGetValue(route.Provider, out var reason))
            {
                // Without credentials: fail right away without building the provider client (it would read the missing key or ADC file).
                return new ActivityEmbeddingGenerator(new NotConfiguredEmbeddingGenerator(route.Provider, route.ModelId, reason, key));
            }

            var provider = _providerTypes[route.ProviderType];
            var context = new ProviderContext(route.Provider, _catalog.Options.Providers[route.Provider], _services);
            IEmbeddingGenerator<string, Embedding<float>> generator = _providerClients.Get(key, () => provider.CreateEmbeddingGenerator(context, route));
            generator = new RetryingEmbeddingGenerator(generator, _catalog.Options.Retry);
            if (_catalog.Options.Telemetry)
            {
                // Trace embeddings like chat: retrieval, memory and tool selection are visible in the request trace.
                var spanLogger = new SpanErrorLogger(_logger);
                var traced = new OpenTelemetryEmbeddingGenerator<string, Embedding<float>>(generator, spanLogger, ZiarnoTelemetry.SourceName);
                spanLogger.KeepMessage = () => traced.EnableSensitiveData;
                DisposeLater(traced);
                generator = traced;
            }

            generator = new HealthEmbeddingGenerator(generator, EmbeddingsPrefix + key, _health);
            // The reservation stays above the model state. The record and the reservation use the same gateway amount.
            return new ActivityEmbeddingGenerator(new UsageTrackingEmbeddingGenerator(generator, route, _reporter, _logger)
            {
                Budget = _budget, DefaultPayer = _defaultPayer, RequirePayer = _requirePayer, RequirePricing = _requirePricing,
                GatewayCostExpected = UsesLiteLlm(route.Provider),
            });
        });

    private bool UsesLiteLlm(string provider) =>
        (_services.GetService(typeof(LiteLlmAttributionRegistry)) as LiteLlmAttributionRegistry)?.Current
            ?.UsesClient(ProviderContext.HttpClientNameFor(provider)) == true;

    /// <summary>
    /// Layer order (from the outside): activity → cost of the whole call → conversation compaction (when the task has <c>Compaction</c>; once per
    /// call, before the first round) → tool loop (turn limits) → round (tool_choice: none after the limit, no-second-chance
    /// mode) → tool preselection (when there is a selector) → nudge after an empty turn → usage record
    /// of every round → failover → [for each model: model settings → model cost → OpenTelemetry → retries →
    /// round timeout (when set) → provider]. The tool loop is above failover,
    /// so every round has its own cost record and its own model choice; retries are closest to the provider. Tool selection is
    /// below the loop: the model sees the narrowed list, while the loop invokes tools from the full catalog.
    /// </summary>
    private IChatClient BuildPipeline(TaskRoute route)
    {
        route = WithEffectiveHedging(route);
        var options = _catalog.Options;
        var candidates = route.Candidates.Select(model => BuildCandidate(model, route)).ToList();
        // Also with a single model: without a fallback nothing is skipped, but the model state (ModelStatuses) is known.
        var dataClasses = (_services.GetService(typeof(LiteLlmOnlyRegistry)) as LiteLlmOnlyRegistry)?.DataClasses;
        IChatClient client = new FallbackChatClient(candidates, _health, options.Failover, route, _reporter, _logger,
            Estimator(route.Primary.ModelAlias), dataClasses);
        client = new UsageTrackingChatClient(client, route, _reporter);
        if (route.UseLiteLlmBudgetPolicy)
        {
            if (dataClasses is null || _services.GetService(typeof(ILiteLlmBudgetPolicy)) is not ILiteLlmBudgetPolicy budgetPolicy)
                throw new InvalidOperationException("The task requires a budget authorization service and a LiteLLM data class profile.");
            IChatClient? local = null;
            string? localAlias = null;
            if (route.LiteLlmBudgetLocalModel is { } model)
            {
                if (!HasClassifiedTransport(model.Provider) || !dataClasses.TrySelect(model.ModelId, dataClasses.HighestRank, out var selected)
                    || selected.Zone != LiteLlmDataZone.Local)
                    throw new InvalidOperationException("The budget model requires an approved local deployment.");
                var localRoute = route with { Candidates = [model], MaxRetries = 0 };
                local = new UsageTrackingChatClient(BuildCandidate(model, localRoute), localRoute, _reporter);
                localAlias = selected.Pin.Alias;
            }
            client = new LiteLlmBudgetChatClient(client, local, localAlias, route.Task, dataClasses, budgetPolicy,
                _services.GetService(typeof(AiAuditEmitter)) as AiAuditEmitter);
        }
        if (route.EmptyTurnNudge is { Length: > 0 } nudge)   // from the task or Tools:EmptyTurnNudge; empty text turns it off
        {
            client = new EmptyTurnChatClient(client, nudge, _logger);
        }

        // The selector is resolved only at first use: it may use Ziarno itself (a cascade from a decision model to an LLM
        // calls Chat(task) in its constructor), and resolving it here would make pipeline construction recursive.
        if (route.ToolPreselection
            && ((_services.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceProviderIsService))
                as Microsoft.Extensions.DependencyInjection.IServiceProviderIsService)?.IsService(typeof(Tools.IToolSelector)) ?? true))
        {
            // The selector receives conversation content and may use separate decision models and embeddings. IToolSelector
            // does not declare whether they are local or their residency, so the safe fallback is the full catalog for the permitted chat model.
            // Explicitly relaxed compliance works as for models: Sensitive only with RelaxSensitive in relaxed mode.
            var restricted = (route.Sensitive && (_compliance.Strict || !_compliance.RelaxSensitive))
                || (_compliance.Strict && route.Residency is not null);
            if (restricted)
            {
                LogConfigWarning(_logger,
                    $"Ziarno: task '{route.Task}': tool preselection skipped, because the global selector does not declare whether it is local or its residency. " +
                    "The chat model will receive the full tool catalog, as required by the task's Sensitive or residency setting.");
            }
            else
            {
                client = new Tools.ToolPreselectionChatClient(
                    client, () => _services.GetService(typeof(Tools.IToolSelector)) as Tools.IToolSelector, options.Tools.PreselectAbove, _logger)
                {
                    Stable = options.Tools.StablePreselection,
                };
            }
        }

        // Tool loop with hard turn limits: the round layer below the loop sends the last round with tool_choice: none
        // (the definitions stay) and, in no-second-chance mode, checks the calls before the loop runs any of them.
        var toolLogger = _loggerFactory.CreateLogger("Ziarno.Tools");
        client = new Tools.ToolRoundChatClient(client, toolLogger);
        client = new Tools.ToolLoopChatClient(
            client,
            new Tools.ToolLoopSettings(
                route.Task, route.MaxToolRounds, route.MaxToolCalls, route.ToolErrors == ToolErrorMode.Fail,
                route.FailOnParallelToolCalls, route.MaxWriteCalls),
            _loggerFactory,
            _services)
        {
            AllowConcurrentInvocation = options.Tools.Concurrent,
            IncludeDetailedErrors = options.Tools.DetailedErrors,
        };
        if (route.Compaction is not null)
        {
            // Above the tool loop: rounds of this turn are not compacted. Below the call cost: GetCost() includes the summary.
            client = new Compaction.CompactionChatClient(client, Compactor(route));
        }

        client = new ActivityChatClient(new CallCostChatClient(client));
        return dataClasses is null ? client : new LiteLlmDataClassChatClient(client, dataClasses);
    }

    private ModelDefaultsChatClient BuildCandidate(ModelRoute model, TaskRoute route)
    {
        var options = _catalog.Options;
        if (_missingCredentials.TryGetValue(model.Provider, out var reason))
        {
            // Without credentials: no provider client, retries or budget; failover skips it, and on its own it only returns an error.
            return new ModelDefaultsChatClient(new NotConfiguredChatClient(model.Provider, model.ModelId, reason), model);
        }

        var provider = options.Providers[model.Provider];
        var reliable = ReliabilityFor(model.Provider);
        var reliableRound = reliable is null ? (int?)null : route.RoundTimeoutSeconds ?? route.TimeoutSeconds ?? provider.TimeoutSeconds ?? 120;
        var longTimeout = CallTimeoutChatClient.LongClientTimeoutSeconds;
        var requestTimeout = reliableRound is null ? route.TimeoutSeconds : longTimeout;
        var headersTimeout = reliableRound is null ? route.HeadersTimeoutSeconds : route.HeadersTimeoutSeconds ?? longTimeout;
        IChatClient client = requestTimeout is null && headersTimeout is null
            ? _providerClients.Get(model.Provider, () => ChatClientOf(model.Provider, provider))
            // The task's own timeout: a separate provider client with a copy of the settings, the same provider name (HTTP client,
            // usage records) and different limits; tasks without their own timeout still share one client.
            : _providerClients.Get(model.Provider, requestTimeout, headersTimeout,
                () => ChatClientOf(model.Provider, provider.WithTimeouts(requestTimeout, headersTimeout)));

        if (reliableRound is int liteLlmTimeout)
        {
            var nativeStream = string.Equals(provider.Type, "Anthropic", StringComparison.OrdinalIgnoreCase)
                || string.Equals(provider.Type, "OpenAI", StringComparison.OrdinalIgnoreCase)
                && provider.Settings.TryGetValue("LiteLlmResponsesRevision", out var revision) && !string.IsNullOrWhiteSpace(revision);
            client = new LiteLlmReliabilityChatClient(client, liteLlmTimeout, route.RoundTimeoutSeconds, nativeStream);
        }
        else
        {
            // On a regular route the per-call timeout and the round timeout keep their existing behavior.
            client = new CallTimeoutChatClient(
                client,
                () => _providerClients.Get(model.Provider, longTimeout, headersTimeout,
                    () => ChatClientOf(model.Provider, provider.WithTimeouts(longTimeout, headersTimeout))),
                model,
                route.Task);
            if (route.RoundTimeoutSeconds is int roundTimeout)
                client = new RoundTimeoutChatClient(client, TimeSpan.FromSeconds(roundTimeout), model, route.Task);
        }

        // The task's retry count replaces the global one; the other retry settings are shared. Without it, the same object is used.
        var retry = route.MaxRetries is { } maxRetries
            ? new RetryOptions
            {
                MaxRetries = maxRetries,
                BaseDelayMs = options.Retry.BaseDelayMs,
                MaxDelayMs = options.Retry.MaxDelayMs,
                MaxRetryAfterSeconds = options.Retry.MaxRetryAfterSeconds,
                TimeoutRetriesWithFallback = options.Retry.TimeoutRetriesWithFallback,
                // A number given for the task also applies with a fallback, together with the ordinary Retry-After limit.
                RetriesWithFallback = maxRetries,
                MaxRetryAfterSecondsWithFallback = options.Retry.MaxRetryAfterSeconds,
            }
            : options.Retry;
        client = new RetryingChatClient(client, retry, _logger, route.StopOnBillingFailure);
        if (options.Telemetry)
        {
            // Cancellation of a losing hedge or by the caller is logged as Debug instead of Warning.
            var spanLogger = new SpanErrorLogger(new CancellationDemotingLogger(_logger));
            var traced = new OpenTelemetryChatClient(client, spanLogger, sourceName: ZiarnoTelemetry.SourceName);
            if (route.Sensitive)
            {
                // OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT may turn on message content for the whole process; not for these tasks.
                traced.EnableSensitiveData = false;
            }

            spanLogger.KeepMessage = () => traced.EnableSensitiveData;
            DisposeLater(traced);
            client = traced;
        }

        // Model cost (budget and the record of an interrupted call) is below the model settings (it sees the final output limit) and above
        // retries (a retry does not reserve again and does not create a second record).
        client = new ModelCostChatClient(client, model, route, _reporter, _budget, _defaultPayer, _logger, Estimator(model.ModelAlias))
        {
            RequireSubject = _requirePayer,
            RequirePricing = _requirePricing,
            GatewayCostExpected = UsesLiteLlm(model.Provider) || reliable is not null,
        };
        return new ModelDefaultsChatClient(client, model);
    }

    /// <summary>The chat client of a provider; one that is not a part of Ziarno gets a layer that turns its exceptions into <see cref="LlmException"/>.</summary>
    private IChatClient ChatClientOf(string name, ProviderOptions provider)
    {
        var client = _providerTypes[provider.Type].CreateChatClient(new ProviderContext(name, provider, _services));
        return IsOwnType(_providerTypes[provider.Type]) ? new OwnProviderChatClient(client, name, provider.TimeoutSeconds) : client;
    }

    // By the assembly and not by the name of the type: an application may register its own class under any name.
    private static bool IsOwnType(IZiarnoProvider provider) =>
        provider.GetType().Assembly.GetName().Name is not ("Ziarno.OpenAI" or "Ziarno.Anthropic" or "Ziarno.Google" or "Ziarno.Ollama");

    /// <summary>The route as it runs: a provider under the gateway's reliability policy turns hedging off for the whole task.</summary>
    private TaskRoute WithEffectiveHedging(TaskRoute route) =>
        route.HedgeAfterSeconds is not null && route.Candidates.Any(model => ReliabilityFor(model.Provider) is not null)
            ? route with { HedgeAfterSeconds = null }
            : route;

    private LiteLlmReliabilityPolicy? ReliabilityFor(string provider) =>
        (_services.GetService(typeof(LiteLlmReliabilityRegistry)) as LiteLlmReliabilityRegistry)
            ?.Find(ProviderContext.HttpClientNameFor(provider));

    internal bool LiteLlmOnlyActive => _catalog.Options.Transport.LiteLlmOnlyEndpoint is not null;
    internal LiteLlmDataClassPolicy? DataClassPolicy =>
        (_services.GetService(typeof(LiteLlmOnlyRegistry)) as LiteLlmOnlyRegistry)?.DataClasses;
    internal bool HasClassifiedTransport(string provider) =>
        (_services.GetService(typeof(LiteLlmOnlyRegistry)) as LiteLlmOnlyRegistry)?.Current?.GovernsProvider(provider) == true;
    internal EmbeddingRoute EmbeddingConfiguration(string name) => _catalog.GetEmbeddings(name);

    internal (ModelRoute Model, IChatClient Client) BindProtectedCacheChat(string task)
    {
        var route = _catalog.GetTask(task);
        if (route.Candidates is not [var primary] || primary.ProviderType != "OpenAICompatible"
            || route.UseLiteLlmBudgetPolicy || route.Compaction is not null)
            throw LiteLlmDataClassPolicy.Refused("The response cache requires a single local Chat Completions deployment.");
        // A pinned task checks the current settings. Both read phases use the pipeline already bound to the model.
        return (primary, primary.LiteLlmPin is null ? Chat(route.Task) : PinnedPipeline(route));
    }

    internal async ValueTask<IAsyncDisposable?> EnterProtectedCacheAsync(CancellationToken ct)
    {
        if (_services.GetService(typeof(Activities.IAiSwitchGate)) is not Activities.IAiSwitchGate gate)
            return null;
        if (Activities.AiSwitchScope.Current is not { } scope)
            throw Activities.AiSwitchScope.Refused();
        return await gate.TryEnterAsync(scope, ct).ConfigureAwait(false) ?? throw Activities.AiSwitchScope.Refused();
    }

    internal async Task<(LiteLlmDataClassPolicy.Deployment Deployment, string DataClass)> ConfirmProtectedCacheRouteAsync(
        string provider, string model, bool embedding, CancellationToken ct)
    {
        if (DataClassPolicy is not { } policy || !HasClassifiedTransport(provider)
            || LiteLlmPinnedRequest.Origin(_catalog.Options.Transport.LiteLlmOnlyEndpoint) is not { } gateway
            || _services.GetService(typeof(IHttpClientFactory)) is not IHttpClientFactory factory)
            throw LiteLlmDataClassPolicy.Refused("The cache requires a LiteLLM data class profile.");

        using var client = factory.CreateClient(ProviderContext.HttpClientNameFor(provider));
        return await new LiteLlmDataClassGate(policy, gateway).ConfirmCachedLocalAsync(model, embedding,
            (request, token) => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token), ct)
            .ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Warning}")]
    private static partial void LogConfigWarning(ILogger logger, string warning);

    [LoggerMessage(Level = LogLevel.Information, EventName = "model.alias.changed",
        Message = "Task {Task} changed its assignment from alias {Previous} to {Current}.")]
    private static partial void LogAliasChanged(ILogger logger, string task, string previous, string current);
}

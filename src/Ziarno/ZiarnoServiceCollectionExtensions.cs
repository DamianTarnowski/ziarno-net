using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ziarno;
using Ziarno.Providers;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration of Ziarno in DI.</summary>
public static class ZiarnoServiceCollectionExtensions
{
    /// <summary>
    /// Health check based on model states: <c>builder.Services.AddHealthChecks().AddZiarno()</c> and <c>app.MapHealthChecks("/health")</c>.
    /// <paramref name="failureStatus"/> is the result when a task has no working model (Degraded by default: an outage of an LLM provider
    /// is not a failure of the instance; use Unhealthy only deliberately, for example in a separate dependency check, not in the hosting liveness probe).
    /// </summary>
    public static IHealthChecksBuilder AddZiarno(
        this IHealthChecksBuilder builder, string name = "ziarno", Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus failureStatus =
            Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded, IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddCheck<ZiarnoHealthCheck>(name, failureStatus, tags ?? ["llm"]);
    }

    /// <summary>
    /// Ready-made registration of the Ziarno health check for <c>.NET Aspire</c>: adds the <see cref="ZiarnoHealthCheck"/> check
    /// with the default tags <c>["llm", "ready"]</c> (matching the Aspire <c>MapDefaultEndpoints</c> pattern) and returns
    /// <see cref="IHealthChecksBuilder"/> for further registrations.
    /// </summary>
    public static IHealthChecksBuilder AddZiarnoHealthChecks(
        this IServiceCollection services, string name = "ziarno", Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus failureStatus =
            Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded, IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddHealthChecks().AddZiarno(name, failureStatus, tags ?? ["llm", "ready"]);
    }

    /// <summary>
    /// Ziarno from the application configuration (it takes the <c>Ziarno</c> section, for example <c>AddZiarno(builder.Configuration)</c>) or from the section itself. Add providers next:
    /// <c>.AddOpenAI().AddOllama()</c>. Registers <see cref="IZiarno"/>, chat clients keyed by task
    /// (<c>[FromKeyedServices("ocr")] IChatClient</c>) and the default <see cref="IChatClient"/> (task <c>default</c>).
    /// </summary>
    public static ZiarnoBuilder AddZiarno(this IServiceCollection services, IConfiguration section) =>
        AddZiarno(services, section, validateOnStart: true);

    /// <summary>
    /// Like <see cref="AddZiarno(IServiceCollection, IConfiguration)"/>, with a choice of when the catalog is validated.
    /// <paramref name="validateOnStart"/> = false: a Ziarno configuration error does not stop application startup; it surfaces as an
    /// <see cref="OptionsValidationException"/> at the first use of <see cref="IZiarno"/> (and at every later one). For applications
    /// where Ziarno sits behind a switch next to an older code path and a wrong setting must not take down the whole application.
    /// By default (true) validation runs at startup: a configuration typo shows up immediately, not at the first customer.
    /// </summary>
    public static ZiarnoBuilder AddZiarno(this IServiceCollection services, IConfiguration section, bool validateOnStart)
    {
        // Accepts the whole application configuration (and takes the "Ziarno" section from it) or the section itself; otherwise
        // AddZiarno(builder.Configuration) would bind the root and end with an empty model catalog.
        // The root itself is never bound: its "Ziarno" section may come from a source added later, and the root also holds unrelated
        // values, for example environment variables such as LANGUAGE.
        var nested = section.GetSection(ZiarnoOptions.SectionName);
        var bound = section is IConfigurationSection && !nested.Exists() ? section : nested;
        // Binding adds to the lists that are already there, so a module and the application registering the same configuration would double them.
        if (!services.Any(item => item.ImplementationInstance is BoundConfiguration earlier && earlier.Same(bound)))
        {
            services.AddSingleton(new BoundConfiguration(bound));
            services.AddOptions<ZiarnoOptions>().Bind(bound);
        }

        return AddCore(services, validateOnStart);
    }

    /// <summary>Ziarno configured in code.</summary>
    public static ZiarnoBuilder AddZiarno(this IServiceCollection services, Action<ZiarnoOptions> configure) =>
        AddZiarno(services, configure, validateOnStart: true);

    /// <summary>Ziarno configured in code, with a choice of when the catalog is validated; see <see cref="AddZiarno(IServiceCollection, IConfiguration, bool)"/>.</summary>
    public static ZiarnoBuilder AddZiarno(this IServiceCollection services, Action<ZiarnoOptions> configure, bool validateOnStart)
    {
        services.AddOptions<ZiarnoOptions>().Configure(configure);
        return AddCore(services, validateOnStart);
    }

    private static ZiarnoBuilder AddCore(IServiceCollection services, bool validateOnStart)
    {
        services.AddHttpClient();
        // Registry of private network policies and TCP keep-alive on the connections of the "ziarno-*" clients.
        services.TryAddSingleton<PrivateNetworkProviderRegistry>();
        services.TryAddSingleton<LiteLlmAttributionRegistry>();
        services.TryAddSingleton<LiteLlmReliabilityRegistry>();
        services.TryAddSingleton<LiteLlmOnlyRegistry>();
        services.TryAddSingleton<ProviderPolicySource>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<ZiarnoOptions>, ProviderValueCleanup>());
        // The first filter runs its code after the others and covers the client's actual transport.
        if (!services.Any(item => item.ServiceType == typeof(IHttpMessageHandlerBuilderFilter)
            && item.ImplementationType == typeof(LiteLlmOnlyFilter)))
            services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, LiteLlmOnlyFilter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            IPostConfigureOptions<Microsoft.Extensions.Http.HttpClientFactoryOptions>, ProviderHttpClientDefaults>());
        services.AddLogging();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IZiarno, ZiarnoClient>();
        services.TryAddSingleton<Ziarno.Audit.AiAuditEmitter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILlmUsageSink, LoggingUsageSink>());
        services.TryAddSingleton<ILlmUsageReporter>(static sp => new SinkUsageReporter(
            sp.GetServices<ILlmUsageSink>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Ziarno.Usage"),
            Ziarno.Budgets.BudgetOptionsSource.Get(sp)?.DefaultSubject,
            sp.GetService<IOptions<ZiarnoOptions>>()?.Value.Telemetry ?? true,
            sp.GetService<Ziarno.Audit.AiAuditEmitter>()));
        // Store of conversation compaction summaries: in process memory; multiple instances need a shared ICompactionStore implementation.
        services.TryAddSingleton<Ziarno.Compaction.ICompactionStore>(static _ => new Ziarno.Compaction.InMemoryCompactionStore());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ZiarnoOptions>, ZiarnoOptionsValidator>());
        if (validateOnStart)
        {
            services.AddOptions<ZiarnoOptions>().ValidateOnStart();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, StartupWarnings>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LiteLlmCatalogStartup>());
        }

        services.TryAddKeyedSingleton<IChatClient>(
            KeyedService.AnyKey,
            static (sp, key) => sp.GetRequiredService<IZiarno>().Chat(NameFrom(key)));
        services.TryAddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            KeyedService.AnyKey,
            static (sp, key) => sp.GetRequiredService<IZiarno>().Embeddings(NameFrom(key)));
        services.TryAddSingleton<IChatClient>(static sp => sp.GetRequiredService<IZiarno>().Chat());
        services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(static sp => sp.GetRequiredService<IZiarno>().Embeddings());
        return new ZiarnoBuilder(services);
    }

    /// <summary>The registration answers for every key, so a key of another kind must not silently get the default task.</summary>
    private static string NameFrom(object? key) => key as string ?? throw new InvalidOperationException(
        $"Ziarno registers clients under the name of a task or an embedding model, which is a string, and the key is {key ?? "null"} ({key?.GetType().Name ?? "null"}).");
}

/// <summary>Further Ziarno configuration: providers and usage sinks.</summary>
public sealed class ZiarnoBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>Custom provider (an <see cref="IZiarnoProvider"/> implementation).</summary>
    public ZiarnoBuilder AddProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
        where TProvider : class, IZiarnoProvider
    {
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IZiarnoProvider, TProvider>());
        return this;
    }

    /// <summary>
    /// Application rule for the context of background jobs: registers <see cref="ZiarnoContextVerifier"/> as a scoped service,
    /// and the rule receives the service provider of that scope (for example the job scope in a worker), so it can check in a database whether
    /// the payer and the person may still act. The rule sees a context that already matches the job record; it returns
    /// <see cref="ZiarnoContextVerification.Verified"/> (the same context or one with fields set by the server, for example the decision model
    /// from the tenant's settings) or <see cref="ZiarnoContextVerification.Denied"/>. An exception in the rule is a transient error, not a
    /// refusal. A second registration replaces the first.
    /// </summary>
    public ZiarnoBuilder AddContextVerifier(Func<IServiceProvider, ZiarnoContext, CancellationToken, ValueTask<ZiarnoContextVerification>> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Services.Replace(ServiceDescriptor.Scoped(sp => new ZiarnoContextVerifier((context, ct) => rule(sp, context, ct))));
        return this;
    }

    /// <summary>
    /// Usage sink that receives usage records (for example to write them to the application's cost table). It is a singleton and gets records
    /// from many calls at the same time; a sink that needs a scoped service creates its own scope for a record. It is registered only as <see cref="ILlmUsageSink"/>: to read
    /// something from it elsewhere, keep that in a singleton of its own and inject it into both.
    /// </summary>
    public ZiarnoBuilder AddUsageSink<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSink>()
        where TSink : class, ILlmUsageSink
    {
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILlmUsageSink, TSink>());
        return this;
    }
}

/// <summary>
/// Configuration validation at application startup, reporting all errors at once. Structural errors always stop startup; missing
/// provider credentials stop it only with <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = true (default). With false, a warning
/// is logged (without secrets) and the provider's models are not configured.
/// </summary>
internal sealed partial class ZiarnoOptionsValidator(IEnumerable<IZiarnoProvider> providers, ILoggerFactory loggerFactory, IServiceProvider services)
    : IValidateOptions<ZiarnoOptions>
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("Ziarno");
    private int _warned;
    private int _complianceWarned;

    public ValidateOptionsResult Validate(string? name, ZiarnoOptions options)
    {
        var all = providers.ToList();

        // Compliance mode: in relaxed mode, violations of residency (and of Sensitive with RelaxSensitive) are not errors.
        var compliance = ZiarnoCompliance.Resolve(options.Compliance, services.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>());
        var errors = ZiarnoCatalog.Validate(options, all.SelectMany(p => p.Types).ToList(), compliance);
        var attribution = LiteLlmAttributionPolicy.Read(options.Transport.LiteLlmAttribution, options.Providers, errors);
        var liteLlmReliability = LiteLlmReliabilityPolicy.Read(options, errors);
        var liteLlmOnly = LiteLlmOnlyPolicy.Read(options, errors);
        _ = LiteLlmDataClassPolicy.Read(options, errors);
        if (options.Transport.IsolateAgentHistory)
        {
            if (liteLlmOnly is null)
                errors.Add("Transport:IsolateAgentHistory requires Transport:LiteLlmOnlyEndpoint.");
            if (services.GetService<IServiceProviderIsService>()?.IsService(typeof(Ziarno.Agents.AgentRunAuthorizationCallback)) != true)
                errors.Add("Transport:IsolateAgentHistory requires AddZiarnoAgentRunAuthorization.");
        }

        IZiarnoProvider? Plugin(string providerName) =>
            options.Providers.TryGetValue(providerName, out var provider)
                ? all.FirstOrDefault(p => p.Types.Contains(provider.Type, StringComparer.OrdinalIgnoreCase))
                : null;
        if (liteLlmOnly is null)
        {
            errors.AddRange(RealtimeCatalog.Validate(
                options,
                providerName => Plugin(providerName)?.SupportsRealtime(options.Providers[providerName]) == true,
                providerName => Plugin(providerName)?.HasBuiltInRealtimeTranscription(options.Providers[providerName]) == true,
                providerName => Plugin(providerName)?.ValidateRealtime(providerName, options.Providers[providerName]) ?? []));
            errors.AddRange(SpeechCatalog.Validate(
                options,
                providerName => Plugin(providerName)?.TextToSpeechCapabilities(options.Providers[providerName]),
                providerName => Plugin(providerName)?.SupportsSpeechToText(options.Providers[providerName]) == true));
            errors.AddRange(ImageCatalog.Validate(options, providerName => Plugin(providerName)?.ImageCapabilities(options.Providers[providerName])));
            errors.AddRange(VideoCatalog.Validate(options, (providerName, modelId) => Plugin(providerName)?.VideoCapabilities(options.Providers[providerName], modelId)));
        }
        errors.AddRange(TokenizerErrors(options));
        var checks = ProviderCredentials.Check(options, all);
        var missing = new List<ProviderCheck>();
        foreach (var check in checks)
        {
            // Order for every provider: structure first, then credentials.
            errors.AddRange(check.Structure.Select(e => $"Providers:{check.Provider}: {e}"));
            if (options.FailOnMissingCredentials)
            {
                errors.AddRange(check.Credentials.Select(e => $"Providers:{check.Provider}: {e}"));
            }
            else if (check.Credentials.Count > 0)
            {
                missing.Add(check);
            }
        }

        var tolerated = ZiarnoCompliance.Violations(options).Where(v => !compliance.Blocks(v)).ToList();
        if (tolerated.Count > 0 && errors.Count == 0 && Interlocked.Exchange(ref _complianceWarned, 1) == 0)
        {
            // One warning at startup with the full list; in strict mode (production) the same configuration will not start.
            LogComplianceRelaxed(_logger, compliance.Source, tolerated.Count, Environment.NewLine,
                string.Join(Environment.NewLine, tolerated.Select(v => " - " + v.Message)));
        }

        if (missing.Count > 0 && errors.Count == 0 && Interlocked.Exchange(ref _warned, 1) == 0)
        {
            // Validation runs at startup and at the first read of the options; warn once, and only when the application starts.
            foreach (var check in missing)
            {
                LogMissingCredentials(_logger, check.Provider, string.Join(" ", check.Credentials));
            }
        }

        if (errors.Count == 0)
        {
            services.GetService<ProviderPolicySource>()?.Update(options, attribution, liteLlmReliability);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    /// <summary>
    /// Token counter: <c>CharsPerToken</c> within a reasonable range, <c>Tokenizer</c> either <c>none</c> or the name of a tokenizer
    /// registered in DI; an explicit configuration without its tokenizer must not silently count in another way.
    /// </summary>
    private IEnumerable<string> TokenizerErrors(ZiarnoOptions options)
    {
        var registered = services.GetServices<Ziarno.Tokens.IZiarnoTokenizer>().Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, model) in options.Models)
        {
            if (model.CharsPerToken is { } ratio && (double.IsNaN(ratio) || ratio < 0.5 || ratio > 20))
            {
                yield return $"Models:{alias}:CharsPerToken: {ratio}: allowed 0.5–20 characters per token.";
            }

            if (model.Tokenizer?.Trim() is { Length: > 0 } name && !string.Equals(name, ZiarnoClient.NoTokenizer, StringComparison.OrdinalIgnoreCase)
                && !registered.Contains(name))
            {
                yield return $"Models:{alias}:Tokenizer: '{name}' is not registered; register an IZiarnoTokenizer with this name in DI " +
                    $"(for example o200k_base) or set '{ZiarnoClient.NoTokenizer}'.";
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Provider {Provider} has no credentials ({Problem}): its models are not configured and tasks go to fallback models (FailOnMissingCredentials = false).")]
    private static partial void LogMissingCredentials(ILogger logger, string provider, string problem);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Ziarno: relaxed compliance mode ({Source}): {Count} requirement violations (data residency, Sensitive) did not stop startup; in strict mode (production) this configuration will not start:{NewLine}{Violations}")]
    private static partial void LogComplianceRelaxed(ILogger logger, string source, int count, string newLine, string violations);
}

/// <summary>The configuration section already bound to the options of this application.</summary>
internal sealed class BoundConfiguration(IConfiguration section)
{
    private readonly IConfiguration _section = section;

    /// <summary>The same place in the same configuration; every <c>GetSection</c> gives a new object, but the reload token is shared.</summary>
    public bool Same(IConfiguration other) => ReferenceEquals(_section, other)
        || (_section is IConfigurationSection mine && other is IConfigurationSection theirs
            && string.Equals(mine.Path, theirs.Path, StringComparison.OrdinalIgnoreCase)
            && ReferenceEquals(mine.GetReloadToken(), theirs.GetReloadToken()));

    private static readonly (string Section, string[] Names)[] Known =
    [
        (nameof(ZiarnoOptions.Providers), Names(typeof(ProviderOptions).GetProperties())),
        (nameof(ZiarnoOptions.Models), Names(typeof(ModelOptions).GetProperties())),
        (nameof(ZiarnoOptions.Tasks), Names(typeof(TaskOptions).GetProperties())),
        (nameof(ZiarnoOptions.Embeddings), Names(typeof(EmbeddingModelOptions).GetProperties())),
    ];

    private static readonly string[] Sections = Names(typeof(ZiarnoOptions).GetProperties());

    /// <summary>Sections that hold settings directly, without entries named by the application.</summary>
    private static readonly (string Section, string[] Names)[] Flat =
    [
        (nameof(ZiarnoOptions.Retry), Names(typeof(RetryOptions).GetProperties())),
        (nameof(ZiarnoOptions.Failover), Names(typeof(FailoverOptions).GetProperties())),
    ];

    /// <summary>
    /// Settings that Ziarno does not know. Binding skips them silently, so "Fallbacks" instead of "Fallback" leaves a task without a fallback model,
    /// and that comes out only when the first model fails. They stop nothing, because an application may keep its own entries there.
    /// Names that start with "_", "$" or "/" are comments.
    /// </summary>
    public IEnumerable<string> Warnings()
    {
        // Sections of the application may lie next to these, so only a name similar to a known one is reported.
        foreach (var key in _section.GetChildren().Select(static c => c.Key).Where(static k => !IsComment(k) && !Sections.Contains(k, StringComparer.OrdinalIgnoreCase)))
        {
            if (Sections.Where(s => IsTypo(key, s)).MinBy(s => Distance(key.ToLowerInvariant(), s.ToLowerInvariant())) is { } close)
            {
                yield return $"{(_section is IConfigurationSection parent ? parent.Path + ":" : "")}{key}: Ziarno has no such section and ignores it. Did you mean '{close}'?";
            }
        }

        foreach (var (name, names) in Flat)
        {
            foreach (var warning in Unknown(_section.GetSection(name), names))
            {
                yield return warning;
            }
        }

        foreach (var (name, names) in Known)
        {
            foreach (var entry in _section.GetSection(name).GetChildren())
            {
                foreach (var warning in Unknown(entry, names))
                {
                    yield return warning;
                }
            }
        }
    }

    private static IEnumerable<string> Unknown(IConfigurationSection entry, string[] names)
    {
        foreach (var key in entry.GetChildren().Select(static c => c.Key))
        {
            if (IsComment(key) || names.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var close = names
                .Where(n => n.StartsWith(key, StringComparison.OrdinalIgnoreCase) || key.StartsWith(n, StringComparison.OrdinalIgnoreCase) || IsTypo(key, n))
                .MinBy(n => Distance(key.ToLowerInvariant(), n.ToLowerInvariant()));
            yield return $"{entry.Path}: Ziarno has no setting '{key}' and ignores it." + (close is null ? "" : $" Did you mean '{close}'?");
        }
    }

    private static bool IsComment(string key) => key is ['_' or '$' or '/', ..];

    /// <summary>"Task", "Retries" or "Provdiers": the same beginning and only a few other letters, fewer of them in short names.</summary>
    private static bool IsTypo(string key, string known)
    {
        var (a, b) = (key.ToLowerInvariant(), known.ToLowerInvariant());
        var shorter = Math.Min(a.Length, b.Length);
        var same = 0;
        while (same < shorter && a[same] == b[same])
        {
            same++;
        }

        if (same == shorter)
        {
            return shorter >= 4 && Math.Abs(a.Length - b.Length) <= 2;
        }

        return same >= 2 && shorter >= 5 && Distance(a, b) <= (same >= 4 ? 3 : 2);
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var change = diagonal + (a[i - 1] == b[j - 1] ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(change, Math.Min(row[j], row[j - 1]) + 1);
            }
        }

        return row[^1];
    }

    private static string[] Names(System.Reflection.PropertyInfo[] properties) => [.. properties.Select(static p => p.Name)];
}

/// <summary>
/// Removes the white space around addresses and keys: a key read from a file usually ends with a line break, and an empty value from a
/// deployment variable means that the setting is not given.
/// </summary>
internal sealed class ProviderValueCleanup : IPostConfigureOptions<ZiarnoOptions>
{
    public void PostConfigure(string? name, ZiarnoOptions options)
    {
        foreach (var provider in options.Providers.Values)
        {
            if (provider is null)
            {
                continue;
            }

            provider.ApiKey = provider.ApiKey?.Trim();
            provider.Endpoint = provider.Endpoint?.Trim() is { Length: > 0 } endpoint ? endpoint : null;
        }
    }
}

/// <summary>
/// The connection policies of the providers (private network, LiteLLM gateway). They come from the configuration that the client was built with:
/// a later edit of the configuration file is validated as well, but it must not change the protection of connections that still use the old one.
/// </summary>
internal sealed class ProviderPolicySource(IServiceProvider services)
{
    private readonly Lock _gate = new();
    private ZiarnoOptions? _current;
    private bool _pinned;

    public void Update(ZiarnoOptions options, LiteLlmAttributionPolicy? attribution, IReadOnlyDictionary<string, LiteLlmReliabilityPolicy> reliability)
    {
        lock (_gate)
        {
            if (!_pinned)
            {
                Apply(options, attribution, reliability);
            }
        }
    }

    /// <summary>Keeps the policies of these options for the life of the application.</summary>
    public void Pin(ZiarnoOptions options)
    {
        lock (_gate)
        {
            if (!_pinned && !ReferenceEquals(_current, options))
            {
                var errors = new List<string>();
                var attribution = LiteLlmAttributionPolicy.Read(options.Transport.LiteLlmAttribution, options.Providers, errors);
                var reliability = LiteLlmReliabilityPolicy.Read(options, errors);
                if (errors.Count > 0)
                {
                    throw new OptionsValidationException("", typeof(ZiarnoOptions), errors);
                }

                Apply(options, attribution, reliability);
            }

            _pinned = true;
        }
    }

    private void Apply(ZiarnoOptions options, LiteLlmAttributionPolicy? attribution, IReadOnlyDictionary<string, LiteLlmReliabilityPolicy> reliability)
    {
        _current = options;
        services.GetService<PrivateNetworkProviderRegistry>()?.Update(options);
        services.GetService<LiteLlmAttributionRegistry>()?.Update(attribution);
        services.GetService<LiteLlmReliabilityRegistry>()?.Update(reliability);
    }
}

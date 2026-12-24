using System.Collections.Concurrent;
using Ziarno.Providers;
using Ziarno.Tokens;

namespace Ziarno;

/// <summary>Token counter in the Ziarno client: an estimate per model, counting by the provider, calibration shared with the pipeline.</summary>
internal sealed partial class ZiarnoClient
{
    /// <summary>Timeout of one count at the provider; a caller that waits longer gets an estimate.</summary>
    internal static readonly TimeSpan TokenCountTimeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, TokenEstimator> _estimators = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IZiarnoTokenCounter> _tokenCounters = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, IZiarnoTokenizer>? _tokenizers;

    public IZiarnoTokenCounter Tokens(string task = ZiarnoKeys.DefaultTask)
    {
        var route = _catalog.GetTask(task);   // unknown task: exception from the catalog
        return _tokenCounters.GetOrAdd("task:" + route.Task, _ => TokenCounter(route.Primary));
    }

    public IZiarnoTokenCounter ModelTokens(string modelAlias)
    {
        if (!_catalog.Options.Models.TryGetValue(modelAlias, out var options))
        {
            throw new InvalidOperationException($"Ziarno: unknown model \"{modelAlias}\" (Ziarno:Models).");
        }

        // As in ChatModel: in strict mode the content does not leave for a model outside the region; the local estimate remains.
        var blocked = _compliance.Strict
            && ZiarnoCompliance.Required(null, _catalog.Options.Compliance.Residency) is { } required
            && !ZiarnoCompliance.Satisfies(options.Local, options.Residency, required)
                ? $"model \"{modelAlias}\" does not have the data residency \"{required}\" required by Compliance:Residency"
                : null;
        return _tokenCounters.GetOrAdd("model:" + modelAlias, _ => TokenCounter(_catalog.ForModel(modelAlias).Primary, blocked));
    }

    /// <summary>Token estimate of a model: one per alias, with calibration shared by the chat pipeline, batches and the counter.</summary>
    internal TokenEstimator Estimator(string modelAlias) => _estimators.GetOrAdd(modelAlias, alias =>
    {
        var model = _catalog.Options.Models[alias];
        var type = _catalog.Options.Providers.TryGetValue(model.Provider, out var provider) ? provider.Type : null;
        return CreateEstimator(model, type, Tokenizers());
    });

    /// <summary>
    /// Estimate from the model configuration: <c>CharsPerToken</c> (a single ratio) → <c>Tokenizer</c> (a name from DI or <c>none</c>) → by default
    /// o200k_base for OpenAI and Azure OpenAI, when registered → the measured family profile.
    /// </summary>
    internal static TokenEstimator CreateEstimator(ModelOptions model, string? providerType, IReadOnlyDictionary<string, IZiarnoTokenizer> tokenizers)
    {
        var profile = TokenProfile.ForProviderType(providerType);
        if (model.CharsPerToken is > 0 and var ratio)
        {
            return new TokenEstimator(profile.WithCharsPerToken(ratio), tokenizer: null);
        }

        IZiarnoTokenizer? chosen;
        if (model.Tokenizer?.Trim() is { Length: > 0 } name)
        {
            chosen = string.Equals(name, NoTokenizer, StringComparison.OrdinalIgnoreCase) ? null
                : tokenizers.TryGetValue(name, out var tokenizer) ? tokenizer
                // With DI, options validation stops the start on this; here it covers an IZiarno built without that validation.
                : throw new InvalidOperationException($"Ziarno: tokenizer \"{name}\" is not registered (register an IZiarnoTokenizer with this name).");
        }
        else
        {
            chosen = ReferenceEquals(profile, TokenProfile.OpenAI) && tokenizers.TryGetValue(DefaultOpenAITokenizer, out var o200k) ? o200k : null;
        }

        // GPT tools with o200k_base have their own fit (schema tokens counted by the tokenizer, not by ratios).
        if (chosen is not null && ReferenceEquals(profile, TokenProfile.OpenAI)
            && string.Equals(chosen.Name, DefaultOpenAITokenizer, StringComparison.OrdinalIgnoreCase))
        {
            profile = TokenProfile.OpenAITokenizer;
        }

        return new TokenEstimator(profile, chosen);
    }

    /// <summary>Value of <c>Models:{m}:Tokenizer</c> that disables the tokenizer.</summary>
    internal const string NoTokenizer = "none";

    /// <summary>Tokenizer of GPT models (gpt-6-luna, gpt-6.1-sol; measured in November 2026).</summary>
    internal const string DefaultOpenAITokenizer = "o200k_base";

    private Dictionary<string, IZiarnoTokenizer> Tokenizers() => LazyInitializer.EnsureInitialized(ref _tokenizers, () =>
        ((_services.GetService(typeof(IEnumerable<IZiarnoTokenizer>)) as IEnumerable<IZiarnoTokenizer>) ?? [])
            .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase));

    private ZiarnoTokenCounter TokenCounter(ModelRoute model, string? blocked = null)
    {
        var options = _catalog.Options.Providers[model.Provider];
        var provider = _providerTypes[options.Type];
        string? reason = null;
        Func<ITokenCountProvider>? factory = null;
        if (blocked is not null)
        {
            reason = blocked;
        }
        else if (LiteLlmOnlyActive)
        {
            reason = "The LiteLLM-only profile uses the local token estimate.";
        }
        else if (_missingCredentials.TryGetValue(model.Provider, out var missing))
        {
            reason = $"provider \"{model.Provider}\" has no credentials: {missing}";
        }
        else if (!provider.SupportsTokenCounting(options))
        {
            reason = $"provider type \"{options.Type}\" has no token counting endpoint";
        }
        else
        {
            factory = () => _providerClients.Get(model.Provider, () =>
                provider.CreateTokenCountProvider(new ProviderContext(model.Provider, options, _services)));
        }

        return new ZiarnoTokenCounter(model, Estimator(model.ModelAlias), factory, reason, TokenCountTimeout, _loggerFactory.CreateLogger("Ziarno.Tokens"));
    }
}

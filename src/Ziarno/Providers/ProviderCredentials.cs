namespace Ziarno.Providers;

/// <summary>Result of checking one provider: structural errors and missing credentials (without the <c>Providers:</c> prefix).</summary>
internal sealed record ProviderCheck(string Provider, IReadOnlyList<string> Structure, IReadOnlyList<string> Credentials);

/// <summary>Checks the providers used by models and embeddings: structure and credentials separately.</summary>
internal static class ProviderCredentials
{
    /// <summary>
    /// Providers in configuration order. Providers that nothing uses are not checked (a key alone from shared secrets
    /// does not block startup); for a provider of an unknown type the catalog reports the error.
    /// </summary>
    public static List<ProviderCheck> Check(ZiarnoOptions options, IReadOnlyCollection<IZiarnoProvider> providers)
    {
        var result = new List<ProviderCheck>();
        var referenced = ZiarnoCatalog.ReferencedProviders(options);
        var keyFileErrors = new List<string>();
        var keyFile = options.Transport.LiteLlmApplicationKeyFile is null
            ? null : LiteLlmOnlyPolicy.Read(options,keyFileErrors);
        foreach (var (providerName, provider) in options.Providers)
        {
            if (!referenced.Contains(providerName))
            {
                continue;
            }

            var plugin = providers.FirstOrDefault(p => p.Types.Contains(provider.Type, StringComparer.OrdinalIgnoreCase));
            if (plugin is not null)
            {
                var credentials = keyFileErrors.Count == 0 && keyFile?.GovernsProvider(providerName) == true
                    ? [] : plugin.ValidateCredentials(providerName, provider).ToArray();
                result.Add(new ProviderCheck(providerName, [.. plugin.Validate(providerName, provider)], credentials));
            }
        }

        return result;
    }

    /// <summary>Providers without credentials → description of what is missing (for model status and the call error), when missing credentials must not stop startup.</summary>
    public static Dictionary<string, string> Missing(ZiarnoOptions options, IReadOnlyCollection<IZiarnoProvider> providers) =>
        options.FailOnMissingCredentials
            ? new(StringComparer.OrdinalIgnoreCase)
            : Check(options, providers).Where(c => c.Credentials.Count > 0)
                .ToDictionary(c => c.Provider, c => string.Join(" ", c.Credentials), StringComparer.OrdinalIgnoreCase);
}

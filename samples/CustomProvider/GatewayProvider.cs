using Microsoft.Extensions.AI;
using Ziarno;
using Ziarno.Providers;

// The reporting service accepts one gateway and always requires authentication.
internal sealed class GatewayProvider(GatewayClientFactory factory) : IZiarnoProvider
{
    public const string Type = "ReportsGateway";
    public const string Endpoint = "https://gateway.example/v1";

    public IReadOnlyCollection<string> Types { get; } = [Type];

    public IEnumerable<string> Validate(string name, ProviderOptions options)
    {
        if (!string.Equals(options.Endpoint, Endpoint, StringComparison.Ordinal))
            yield return $"Endpoint must be {Endpoint}.";

        if (options.Settings.Count != 0)
            yield return "Settings overrides are disabled for the reporting gateway.";
    }

    public IEnumerable<string> ValidateCredentials(string name, ProviderOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            yield return "ApiKey is required for the reporting gateway.";
    }

    // Ziarno owns each client. The factory must return a fresh instance.
    public IChatClient CreateChatClient(ProviderContext context) => factory.Create(context);
}

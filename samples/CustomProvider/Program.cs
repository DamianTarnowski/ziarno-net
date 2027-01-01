using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno;

// Build the real client without sending it a request. Each check has a fresh container.
using (var app = Build(failOnMissingCredentials: true, provider => provider.ApiKey = "offline-only"))
{
    var ai = app.GetRequiredService<IZiarno>();
    var model = ai.Route("summarize").Primary;
    _ = ai.Chat("summarize");
    _ = ai.Chat("summarize");
    if (model.ProviderType != GatewayProvider.Type || model.ModelId != "summary-v1" ||
        app.GetRequiredService<GatewayClientFactory>().Created != 1)
        throw new InvalidOperationException("The task should build one gateway client and reuse it.");

    Console.WriteLine($"summarize uses {model.ProviderType} at {model.Provider} with model {model.ModelId}.");
}

ExpectValidationError("Endpoint", false, provider => provider.Endpoint = "https://other.example/v1");
ExpectValidationError("Settings", false, provider => provider.Settings["RequireApiKey"] = "false");
ExpectValidationError("ApiKey", true);

using (var app = Build(failOnMissingCredentials: false))
{
    var ai = app.GetRequiredService<IZiarno>();
    var factory = app.GetRequiredService<GatewayClientFactory>();
    var chat = ai.Chat("summarize");
    if (ai.ModelStatuses().Single().State != ModelState.NotConfigured || factory.Created != 0)
        throw new InvalidOperationException("The provider without a key should have stayed disabled.");

    // Only the disabled task is called. It has no fallback, so the error comes from Ziarno.
    try
    {
        await chat.GetResponseAsync("Check configuration.");
        throw new InvalidOperationException("Expected a local missing-credentials error.");
    }
    catch (LlmException error) when (error.Kind == LlmErrorKind.Unauthorized &&
        error.ProviderCode == "missing_credentials" && error.StatusCode is null)
    {
        if (factory.Created != 0)
            throw new InvalidOperationException("A disabled provider client was created.");

        Console.WriteLine("NotConfigured. Ziarno rejected the call locally without creating a gateway client.");
    }
}

static ServiceProvider Build(bool failOnMissingCredentials, Action<ProviderOptions>? configure = null)
{
    var services = new ServiceCollection();
    services.AddSingleton<GatewayClientFactory>();
    services.AddZiarno(options =>
    {
        options.FailOnMissingCredentials = failOnMissingCredentials;
        var provider = new ProviderOptions { Type = GatewayProvider.Type, Endpoint = GatewayProvider.Endpoint };
        configure?.Invoke(provider);
        options.Providers["reports"] = provider;
        options.Models["writer"] = new() { Provider = "reports", Model = "summary-v1" };
        options.Tasks["summarize"] = new() { Model = "writer" };
    }).AddProvider<GatewayProvider>();
    return services.BuildServiceProvider();
}

static void ExpectValidationError(string setting, bool failOnMissingCredentials, Action<ProviderOptions>? configure = null)
{
    using var app = Build(failOnMissingCredentials, configure);
    try
    {
        _ = app.GetRequiredService<IZiarno>();
    }
    catch (OptionsValidationException error) when (error.Failures.Any(failure =>
        failure.StartsWith($"Providers:reports: {setting} ", StringComparison.Ordinal)))
    {
        Console.WriteLine($"Configuration rejected for {setting}.");
        return;
    }

    throw new InvalidOperationException($"Expected validation to reject {setting}.");
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Ziarno.Tests;

/// <summary>
/// When the catalog is validated: by default at application startup, and with <c>validateOnStart: false</c> only on the first use of
/// <see cref="IZiarno"/>. The latter is for an application where Ziarno is behind a feature switch and a wrong setting must not stop
/// the whole application from starting.
/// </summary>
public sealed class StartupValidationTests
{
    /// <summary>A catalog with a structural error: the task points to a model that does not exist.</summary>
    private static void Broken(ZiarnoOptions options)
    {
        options.Providers["azure"] = new() { Type = "AzureOpenAI", Endpoint = "https://example.openai.azure.com", ApiKey = "klucz" };
        options.Models["sol"] = new() { Provider = "azure", Model = "gpt-6.1-sol-eu" };
        options.Tasks["czat"] = new() { Model = "nie-ma-takiego" };
    }

    private static void Valid(ZiarnoOptions options)
    {
        Broken(options);
        options.Tasks["czat"].Model = "sol";
    }

    /// <summary>A real host start: this is where .NET validates the options marked for validation at startup.</summary>
    private static IHost Host(Action<IServiceCollection> configure) =>
        new HostBuilder().ConfigureServices(configure).Build();

    [Fact]
    public async Task By_default_a_catalog_error_stops_the_host_start()
    {
        using var host = Host(services => services.AddZiarno(Broken).AddOpenAI());

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("nie-ma-takiego", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_startup_validation_the_host_starts_and_the_error_appears_on_first_use()
    {
        using var host = Host(services => services.AddZiarno(Broken, validateOnStart: false).AddOpenAI());

        await host.StartAsync(TestContext.Current.CancellationToken);   // application startup does not depend on the Ziarno catalog

        // The first and every later use: a configuration error with the same text as at startup.
        var first = Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IZiarno>());
        var second = Assert.Throws<OptionsValidationException>(() => host.Services.GetRequiredService<IZiarno>());
        Assert.Contains("nie-ma-takiego", first.Message, StringComparison.Ordinal);
        Assert.Contains("nie-ma-takiego", second.Message, StringComparison.Ordinal);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Without_startup_validation_a_valid_catalog_works_as_usual()
    {
        using var host = Host(services => services.AddZiarno(Valid, validateOnStart: false).AddOpenAI());

        await host.StartAsync(TestContext.Current.CancellationToken);
        var ai = host.Services.GetRequiredService<IZiarno>();

        Assert.Equal("sol", ai.Route("czat").Primary.ModelAlias);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("Retry:MaxRetries")]
    [InlineData("Retry:MaxRetryAfterSeconds")]
    [InlineData("Retry:TimeoutRetriesWithFallback")]
    [InlineData("Retry:RetriesWithFallback")]
    [InlineData("Retry:MaxRetryAfterSecondsWithFallback")]
    [InlineData("Retry:BaseDelayMs")]
    public void Negative_retry_setting_is_a_startup_error(string setting)
    {
        var options = CatalogTests.Config();
        ZiarnoCatalog.Build(options, ["AzureOpenAI", "OpenAI", "Ollama"]);
        switch (setting)
        {
            case "Retry:MaxRetries": options.Retry.MaxRetries = -1; break;
            case "Retry:MaxRetryAfterSeconds": options.Retry.MaxRetryAfterSeconds = -1; break;
            case "Retry:TimeoutRetriesWithFallback": options.Retry.TimeoutRetriesWithFallback = -1; break;
            case "Retry:RetriesWithFallback": options.Retry.RetriesWithFallback = -1; break;
            case "Retry:MaxRetryAfterSecondsWithFallback": options.Retry.MaxRetryAfterSecondsWithFallback = -1; break;
            default: options.Retry.BaseDelayMs = -1; break;
        }

        var error = Assert.Throws<InvalidOperationException>(() => ZiarnoCatalog.Build(options, ["AzureOpenAI", "OpenAI", "Ollama"]));
        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
    }
}

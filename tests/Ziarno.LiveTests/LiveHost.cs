using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;

namespace Ziarno.LiveTests;

/// <summary>Credentials and switches of the live tests. A missing key skips the tests of that provider, it does not fail them.</summary>
internal static class LiveHost
{
    private static readonly IConfigurationRoot Config = new ConfigurationBuilder()
        .AddUserSecrets(typeof(LiveHost).Assembly, optional: true)
        .AddEnvironmentVariables()
        .Build();

    // One budget for the whole run, so a test in a loop cannot spend more than the limit.
    private static readonly InMemoryLlmBudget RunBudget = new(new BudgetLimits(TenantDaily: decimal.TryParse(
        Environment.GetEnvironmentVariable("ZIARNO_LIVE_BUDGET_USD"), NumberStyles.Number, CultureInfo.InvariantCulture, out var limit) ? limit : 1m));

    /// <summary>The small model of each provider: test alias → (provider, model).</summary>
    public static readonly string[] Aliases = ["gpt", "claude", "gemini", "ollama"];

    public static TheoryData<string> Cloud => ["gpt", "claude", "gemini"];

    public static TheoryData<string> All => [.. Aliases];

    private static string? Key(string provider) => Config[$"Ziarno:Providers:{provider}:ApiKey"] is { Length: > 0 } key ? key : null;

    private static string VertexCredentials => Config["Ziarno:Providers:vertex:Settings:CredentialsPath"]
        ?? Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS") ?? "";

    private static string? OllamaEndpoint => Config["Ziarno:Providers:ollama:Endpoint"];

    private static bool Available(string alias) => alias switch
    {
        "gpt" => Key("openai") is not null,
        "claude" => Key("anthropic") is not null,
        "gemini" => File.Exists(VertexCredentials) || Key("gemini") is not null,
        _ => OllamaEndpoint is not null,
    };

    /// <summary>Skips the test unless live tests are switched on and the providers of <paramref name="aliases"/> have credentials.</summary>
    public static void Require(params string[] aliases)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ZIARNO_LIVE") == "1", "Live tests call paid models. Set ZIARNO_LIVE=1 to run them.");
        foreach (var alias in aliases)
        {
            Assert.SkipUnless(Available(alias), $"No credentials for '{alias}' (docs/testing.md).");
        }
    }

    public static void Configure(ZiarnoOptions options)
    {
        options.UseKnownPricing = true;
        if (Available("gpt"))
        {
            options.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, ApiKey = Key("openai") };
            options.Models["gpt"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low" };
        }

        if (Available("claude"))
        {
            options.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, ApiKey = Key("anthropic") };
            options.Models["claude"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5", Reasoning = "none" };
        }

        if (Available("gemini"))
        {
            options.Providers["google"] = File.Exists(VertexCredentials)
                ? new() { Type = GoogleProvider.VertexType, Settings = { ["CredentialsPath"] = VertexCredentials } }
                : new() { Type = GoogleProvider.GeminiApiType, ApiKey = Key("gemini") };
            options.Models["gemini"] = new() { Provider = "google", Model = "gemini-3.8-flash", Reasoning = "low" };
        }

        if (Available("ollama"))
        {
            options.Providers["ollama"] = new() { Type = OllamaProvider.Type, Endpoint = OllamaEndpoint };
            options.Models["ollama"] = new() { Provider = "ollama", Model = Config["Ziarno:Models:ollama:Model"] ?? "gemma4:26b", Reasoning = "none", Local = true };
        }

        foreach (var alias in options.Models.Keys)
        {
            options.Tasks[alias] = new() { Model = alias };
        }
    }

    public static ServiceProvider Build(Action<ZiarnoOptions>? configure = null, UsageLog? usage = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddFilter("System.Net.Http", LogLevel.Warning));
        services.AddSingleton<ILlmBudget>(RunBudget);
        services.AddSingleton(new BudgetOptions { DefaultSubject = new BudgetSubject("live-tests") });
        if (usage is not null)
        {
            services.AddSingleton<ILlmUsageSink>(usage);
        }

        services.AddZiarno(options =>
        {
            Configure(options);
            configure?.Invoke(options);
        }).AddOpenAI().AddAnthropic().AddGoogle().AddOllama();
        if (Environment.GetEnvironmentVariable("ZIARNO_CAPTURE_DIR") is { Length: > 0 } folder)
        {
            foreach (var provider in (string[])["openai", "anthropic", "google", "ollama"])
            {
                services.AddHttpClient($"ziarno-{provider}").AddHttpMessageHandler(() => new CaptureHandler(folder, provider));
            }
        }

        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    public static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);
}

/// <summary>Collects the usage records of one test.</summary>
internal sealed class UsageLog : ILlmUsageSink
{
    private readonly ConcurrentQueue<LlmUsageRecord> _records = new();

    public IReadOnlyList<LlmUsageRecord> Records => [.. _records];

    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
    {
        _records.Enqueue(record);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Writes the bodies of model requests and responses to files, as material for new fixtures. Headers are left out, because they contain keys.
/// The client that exchanges Google credentials for tokens has another name, so its traffic is never captured.
/// </summary>
internal sealed class CaptureHandler(string folder, string provider) : DelegatingHandler
{
    private static int _number;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var name = Path.Combine(folder, $"{Interlocked.Increment(ref _number):000}-{provider}");
        if (request.Content is not null)
        {
            await File.WriteAllBytesAsync(name + "-request.json", await request.Content.ReadAsByteArrayAsync(cancellationToken), cancellationToken);
        }

        var response = await base.SendAsync(request, cancellationToken);
        await response.Content.LoadIntoBufferAsync(cancellationToken);
        var extension = response.Content.Headers.ContentType?.MediaType switch
        {
            "text/event-stream" => "sse",
            "application/x-ndjson" => "ndjson",
            _ => "json",
        };
        await File.WriteAllBytesAsync(
            $"{name}-response-{(int)response.StatusCode}.{extension}", await response.Content.ReadAsByteArrayAsync(cancellationToken), cancellationToken);
        return response;
    }
}

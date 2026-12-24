using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Mistakes in provider settings that used to surface only at the first call, or not at all.</summary>
public sealed class ProviderValuesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Answer = """{"id":"msg_1","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""";

    private static Dictionary<string, string?> Settings(params (string Key, string? Value)[] changes)
    {
        var values = new Dictionary<string, string?>
        {
            ["Ziarno:Providers:p:Type"] = "Anthropic",
            ["Ziarno:Providers:p:ApiKey"] = "offline-fixture",
            ["Ziarno:Models:a:Provider"] = "p",
            ["Ziarno:Models:a:Model"] = "claude-haiku-5-5",
            ["Ziarno:Models:b:Provider"] = "p",
            ["Ziarno:Models:b:Model"] = "claude-haiku-5-5",
            ["Ziarno:Tasks:default:Model"] = "a",
            ["Ziarno:Tasks:default:Fallback:0"] = "b",
        };
        foreach (var (key, value) in changes) values["Ziarno:" + key] = value;
        return values;
    }

    private static ServiceProvider Host(IConfiguration configuration, int times = 1)
    {
        var services = new ServiceCollection();
        for (var i = 0; i < times; i++) services.AddZiarno(configuration).AddAnthropic().AddOpenAI().AddGoogle().AddOllama();
        return services.BuildServiceProvider();
    }

    private static IConfigurationRoot Configuration(params (string Key, string? Value)[] changes) => new ConfigurationBuilder().AddInMemoryCollection(Settings(changes)).Build();

    [Theory]
    [InlineData("Anthropic", "Providers:p:Endpoint", "my-gateway.example.com")]
    [InlineData("AzureOpenAI", "Providers:p:Endpoint", "my-resource.openai.azure.com")]
    [InlineData("OpenAI", "Providers:p:Endpoint", "api.openai.com/v1")]
    [InlineData("GeminiApi", "Providers:p:Endpoint", "generativelanguage.googleapis.com")]
    [InlineData("Anthropic", "Providers:p:TimeoutSeconds", "0")]
    [InlineData("Anthropic", "Providers:p:TimeoutSeconds", "-1")]
    [InlineData("OpenAI", "Providers:p:TimeoutSeconds", "2000000000")]
    [InlineData("OpenAI", "Providers:p:Settings:StreamIdleTimeoutSeconds", "-1")]
    [InlineData("Ollama", "Providers:p:Settings:HeadersTimeoutSeconds", "soon")]
    [InlineData("OpenAI", "Providers:p:ApiKey", "sk-first\nsk-second")]
    public void Mistake_is_reported_at_the_start_and_names_the_setting(string type, string key, string value)
    {
        using var host = Host(Configuration(("Providers:p:Type", type), (key, value)));

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IZiarno>());

        Assert.Contains(key.Split(':')[^1], error.Message, StringComparison.Ordinal);
        Assert.Contains("Providers:p", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task White_space_around_a_key_and_an_address_does_not_matter_and_an_empty_address_is_the_default()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Answer));
        await using var host = Host(Configuration(("Providers:p:ApiKey", "offline-fixture\r\n"), ("Providers:p:Endpoint", " " + server.Url + " ")));

        Assert.Equal("ok", (await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("x", cancellationToken: Ct)).Text);
        Assert.Equal("offline-fixture", server.Requests[0].Headers["x-api-key"]);

        await using var empty = Host(Configuration(("Providers:p:Endpoint", "")));
        Assert.NotNull(empty.GetRequiredService<IZiarno>().Chat());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Registering_the_same_configuration_twice_changes_nothing(bool section)
    {
        var configuration = Configuration(("Models:a:Pricing:InputPerMillion", "1"), ("Models:a:Pricing:Changes:0:EffectiveFrom", "2030-01-01"), ("Models:a:Pricing:Changes:0:InputPerMillion", "2"));
        var services = new ServiceCollection();
        for (var i = 0; i < 2; i++) services.AddZiarno(section ? configuration.GetSection("Ziarno") : configuration).AddAnthropic();
        using var host = services.BuildServiceProvider();

        Assert.NotNull(host.GetRequiredService<IZiarno>());
        var options = host.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        Assert.Equal(["b"], options.Tasks["default"].Fallback);
        Assert.Single(options.Models["a"].Pricing!.Changes!);
    }

    [Fact]
    public async Task Model_repeated_in_the_route_is_asked_once()
    {
        await using var server = new FaultyProvider(FaultyReply.Status(500), FaultyReply.Status(500), FaultyReply.Status(500), FaultyReply.Status(500));
        await using var host = Host(Configuration(("Providers:p:Endpoint", server.Url), ("Retry:MaxRetries", "0"), ("Tasks:default:Fallback:1", "b"), ("Tasks:default:Fallback:2", "a")));

        await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("x", cancellationToken: Ct));

        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Edited_configuration_file_does_not_change_the_protection_of_a_running_client(bool protectedAtStart)
    {
        var values = Settings(("Providers:p:Type", "Ollama"), ("Providers:p:Endpoint", "http://localhost:1"), ("Providers:p:Settings:PrivateNetwork", protectedAtStart ? "true" : null));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var host = Host(configuration);
        _ = host.GetRequiredService<IZiarno>();
        var registry = host.GetRequiredService<Ziarno.Providers.PrivateNetworkProviderRegistry>();
        var monitor = host.GetRequiredService<IOptionsMonitor<ZiarnoOptions>>();
        Assert.Equal(protectedAtStart, registry.TryGetPolicy("ziarno-p", out _));

        configuration["Ziarno:Providers:p:Settings:PrivateNetwork"] = protectedAtStart ? null : "true";
        configuration.Reload();
        _ = monitor.CurrentValue;

        Assert.Equal(protectedAtStart, registry.TryGetPolicy("ziarno-p", out _));
    }
}

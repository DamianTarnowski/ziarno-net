using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using Ziarno.Budgets;

namespace Ziarno.Tests;

/// <summary>What an application registers next to <c>AddZiarno</c>, and in which order.</summary>
public sealed class RegistrationTests
{
    private static readonly Dictionary<string, string?> Assistant = new()
    {
        ["Ziarno:Providers:local:Type"] = "Ollama",
        ["Ziarno:Models:small:Provider"] = "local",
        ["Ziarno:Models:small:Model"] = "gemma4:e4b",
        ["Ziarno:Tasks:assistant:Model"] = "small",
    };

    [Fact]
    public void Configuration_source_added_after_AddZiarno_counts()
    {
        using var configuration = new ConfigurationManager();
        var services = new ServiceCollection();
        services.AddZiarno(configuration).AddOllama();
        configuration.AddInMemoryCollection(Assistant);

        using var provider = services.BuildServiceProvider();
        Assert.Equal("small", provider.GetRequiredService<IZiarno>().Route("assistant").Primary.ModelAlias);
    }

    [Fact]
    public void Unrelated_values_in_the_root_of_the_configuration_are_not_read()
    {
        // LANGUAGE is a standard Linux variable; CreateApplicationBuilder puts environment variables into the root.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("LANGUAGE", "en_US:en"), new("Tasks:nightly:Model", "x")]).Build();
        using var provider = new ServiceCollection().AddZiarno(configuration).AddOllama().Services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
        Assert.Null(options.Language);
        Assert.Empty(options.Tasks);
    }

    [Fact]
    public void The_section_itself_is_accepted_too()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Assistant).Build();
        using var provider = new ServiceCollection().AddZiarno(configuration.GetSection("Ziarno")).AddOllama().Services.BuildServiceProvider();

        Assert.Equal("small", provider.GetRequiredService<IZiarno>().Route("assistant").Primary.ModelAlias);
    }

    [Theory]
    [InlineData("Add")]
    [InlineData("TryAdd")]
    [InlineData("Configure")]
    public async Task Budget_options_work_as_an_object_and_through_Configure(string way)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m)));
        services.AddZiarno(new ConfigurationBuilder().AddInMemoryCollection(Assistant).Build()).AddOllama();
        switch (way)
        {
            case "Configure":
                services.Configure<BudgetOptions>(o => o.RequireSubject = true);
                break;
            case "TryAdd":
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(services, new BudgetOptions { RequireSubject = true });
                break;
            default:
                services.AddSingleton(new BudgetOptions { RequireSubject = true });
                break;
        }

        await using var provider = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.GetRequiredService<IZiarno>().Chat("assistant").GetResponseAsync("Hello", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("RequireSubject", error.Message);
    }

    [Fact]
    public void A_key_that_is_not_a_task_name_does_not_get_the_default_task()
    {
        var values = new Dictionary<string, string?>(Assistant) { ["Ziarno:Tasks:default:Model"] = "small" };
        using var provider = new ServiceCollection().AddZiarno(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).AddOllama()
            .Services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredKeyedService<IChatClient>("assistant"));
        Assert.Contains("Monday", Assert.Throws<InvalidOperationException>(() => provider.GetRequiredKeyedService<IChatClient>(DayOfWeek.Monday)).Message);
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredKeyedService<IEmbeddingGenerator<string, Embedding<float>>>(DayOfWeek.Monday));
    }

    [Theory]
    [InlineData("720p", true, 40)]
    [InlineData("4K", true, 60)]
    [InlineData("720p", false, 10)]
    [InlineData("1080p", false, 20)]
    [InlineData(null, true, 40)]
    public void Video_with_audio_is_not_charged_at_the_rate_without_it(string? resolution, bool audio, int cents)
    {
        var pricing = new ModelPricing
        {
            VideoPerSecond = 0.20m,
            VideoWithAudioPerSecond = 0.40m,
            VideoPerSecondByResolution = new() { ["720p"] = 0.10m },
            VideoWithAudioPerSecondByResolution = new() { ["4K"] = 0.60m },
        };

        Assert.Equal(cents / 100m, pricing.VideoRatePerSecond(resolution, audio));
    }
}

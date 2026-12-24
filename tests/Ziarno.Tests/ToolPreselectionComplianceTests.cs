using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// The privacy requirement also covers tool selection. The local servers return only HTTP errors: the tests check where
/// the conversation content really went, without simulating the model's behavior or making up its responses.
/// </summary>
public sealed class ToolPreselectionComplianceTests
{

    [Fact]
    public void Sensitive_pipeline_does_not_even_resolve_the_factory_of_an_unknown_selector()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["local"] = new() { Type = "Ollama", Endpoint = "http://127.0.0.1:1" };
            o.Models["local"] = new() { Provider = "local", Model = "gemma4:26b", Local = true };
            o.Tasks["default"] = new() { Model = "local", Sensitive = true };
        }).AddOllama();
        services.AddSingleton<IToolSelector>(_ => throw new InvalidOperationException("The selector factory should not run."));
        using var provider = services.BuildServiceProvider();

        Assert.Null(provider.GetRequiredService<IZiarno>().Chat().GetService<ToolPreselectionChatClient>());
    }
}

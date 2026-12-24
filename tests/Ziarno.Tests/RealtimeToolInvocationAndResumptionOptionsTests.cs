using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Ollama;

namespace Ziarno.Tests;

public sealed class RealtimeToolInvocationAndResumptionOptionsTests
{
    [Fact]
    public void Application_tool_executor_does_not_install_the_MEAI_loop_while_the_default_still_has_it()
    {
        using var services = new ServiceCollection().AddLogging().AddZiarno(options =>
        {
            options.Providers["vertex"] = new() { Type = "Vertex", Settings = new() { ["CredentialsPath"] = "/missing-adc.json", ["ProjectId"] = "test", ["LiveLocation"] = "us-central1" } };
            options.FailOnMissingCredentials = false;
            options.Models["live"] = new() { Provider = "vertex", Model = "gemini-3.8-live" };
            options.Realtime.Tasks["manual"] = new() { Model = "live", InvokeTools = false };
            options.Realtime.Tasks["auto"] = new() { Model = "live" };
        }).AddGoogle().Services.BuildServiceProvider();
        var ai = services.GetRequiredService<IZiarno>();
        Assert.IsNotType<FunctionInvokingRealtimeClient>(ai.Realtime("manual"));
        Assert.IsType<FunctionInvokingRealtimeClient>(ai.Realtime("auto"));
    }

    [Fact]
    public void Explicitly_disabling_resumption_removes_the_handle_even_from_the_raw_setup()
    {
        var setup = GeminiLiveProtocol.Setup(new RealtimeSessionOptions
        {
            RawRepresentationFactory = () => new System.Text.Json.Nodes.JsonObject { ["sessionResumption"] = new System.Text.Json.Nodes.JsonObject() },
        }, "models/gemini-3.8-live", new(false, 0, 0, Resumption: false), "stary-uchwyt");
        Assert.False(setup["setup"]!.AsObject().ContainsKey("sessionResumption"));
    }

}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Task settings: the number of retries per task (<see cref="TaskOptions.MaxRetries"/>, the global value stays the default)
/// and strict tools per task or per request (<see cref="TaskOptions.StrictTools"/>, <see cref="ZiarnoKeys.StrictTools"/>)
/// instead of one shared provider setting. Checked on a local <see cref="FaultyProvider"/> (error codes, real recorded
/// responses) and on the bodies of the requests it receives.
/// </summary>
public sealed class TaskRetryAndStrictToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ServiceProvider Host(string type, FaultyProvider server, Action<ZiarnoOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 3;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            o.Providers["p"] = new()
            {
                Type = type, Endpoint = type == "Anthropic" ? server.Url.TrimEnd('/') : server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10,
            };
            o.Models["m"] = new() { Provider = "p", Model = type == "Anthropic" ? "claude-haiku-5-5" : "gpt-6.1-sol", Reasoning = type == "OpenAI" ? "low" : null };
            o.Tasks["globalne"] = new() { Model = "m" };
            o.Tasks["jedno"] = new() { Model = "m", MaxRetries = 1 };
            o.Tasks["bez"] = new() { Model = "m", MaxRetries = 0 };
            o.Tasks["bez-strict"] = new() { Model = "m", StrictTools = false };
            configure?.Invoke(o);
        }).AddOpenAI().AddAnthropic();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("globalne", 4)]
    [InlineData("jedno", 2)]
    [InlineData("bez", 1)]
    public async Task Task_retries_replace_the_global_value(string task, int expectedRequests)
    {
        await using var server = new FaultyProvider(FaultyReply.ServerError(503));
        await using var host = Host("OpenAI", server);

        var error = await Assert.ThrowsAsync<LlmException>(
            () => host.GetRequiredService<IZiarno>().Chat(task).GetResponseAsync("Cześć.", cancellationToken: Ct));

        Assert.True(error.IsTransient);
        Assert.Equal(expectedRequests, server.Requests.Count);
    }

    [Fact]
    public async Task Task_retry_ends_with_a_response_after_an_error()
    {
        await using var server = new FaultyProvider(FaultyReply.ServerError(503), FaultyReply.Body(Fixture("responses-cache-write.json")));
        await using var host = Host("OpenAI", server);

        var response = await host.GetRequiredService<IZiarno>().Chat("jedno").GetResponseAsync("Cześć.", cancellationToken: Ct);

        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public void Negative_task_retry_count_stops_startup()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "OpenAI", ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "gpt-6.1-sol" };
            o.Tasks["zle"] = new() { Model = "m", MaxRetries = -1 };
        }).AddOpenAI();
        using var host = services.BuildServiceProvider();

        var error = Assert.ThrowsAny<Exception>(() => host.GetRequiredService<IZiarno>());
        Assert.Contains("Tasks:zle: MaxRetries", error.ToString(), StringComparison.Ordinal);
    }

    private static readonly JsonElement Schema = JsonDocument.Parse(
        """{"type":"object","properties":{"nip":{"type":"string"}},"required":["nip"],"additionalProperties":false}""").RootElement;

    private static ChatOptions WithTool(bool? strict = null)
    {
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("lookup_company", "Dane firmy.", Schema)] };
        if (strict is { } value)
        {
            options.AdditionalProperties = new() { [ZiarnoKeys.StrictTools] = value };
        }

        return options;
    }

    private static JsonObject Tool(string body) =>
        JsonNode.Parse(body)!["tools"]!.AsArray().OfType<JsonObject>().Single(t => (string?)t["name"] == "lookup_company");

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("Anthropic")]
    public async Task Strict_tools_of_provider_task_and_call_the_call_takes_precedence(string type)
    {
        var reply = type == "OpenAI" ? Fixture("responses-cache-write.json") : Fixture("anthropic-web-search.json");
        await using var server = new FaultyProvider(FaultyReply.Body(reply));
        await using var host = Host(type, server);
        var ai = host.GetRequiredService<IZiarno>();

        await ai.Chat("globalne").GetResponseAsync("Sprawdź NIP.", WithTool(), Ct);                 // provider: strict
        await ai.Chat("bez-strict").GetResponseAsync("Sprawdź NIP.", WithTool(), Ct);              // task: not strict
        await ai.Chat("globalne").GetResponseAsync("Sprawdź NIP.", WithTool(strict: false), Ct);   // request: not strict
        await ai.Chat("bez-strict").GetResponseAsync("Sprawdź NIP.", WithTool(strict: true), Ct);  // the request takes precedence

        var strict = server.Bodies.Select(b => Tool(b)["strict"]?.GetValue<bool>()).ToList();
        if (type == "OpenAI")
        {
            Assert.Equal([true, false, false, true], strict);   // Responses always sends strict (true or false)
        }
        else
        {
            Assert.Equal([true, null, null, true], strict);     // Anthropic: the field is present only with strict
        }

        // The Ziarno key does not reach the request body.
        Assert.All(server.Bodies, b => Assert.DoesNotContain(ZiarnoKeys.StrictTools, b, StringComparison.Ordinal));
    }
}

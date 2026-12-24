using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// An application's own tool loop: when <c>ChatOptions.Tools</c> holds only declarations, a call to a tool outside the list returns
/// to the caller after one round, without a "not found" reply from the MEAI loop and without an extra round. With at least one
/// invocable tool the MEAI loop replies to the model and runs another round. Responses are
/// Claude Haiku 5.5 recordings (a call to <c>otworz_skrzynke</c>) served by a local <see cref="FaultyProvider"/>.
/// </summary>
public sealed class ToolLoopDeclarationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly JsonElement Schema = JsonDocument.Parse(
        """{"type":"object","properties":{"nip":{"type":"string"}},"required":["nip"]}""").RootElement;

    private static ServiceProvider Host(FaultyProvider server, ToolErrorMode errors = ToolErrorMode.Model)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["czat"] = new() { Model = "haiku", EmptyTurnNudge = "", ToolErrors = errors };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    private static async Task<ChatResponse> CallAsync(IChatClient chat, ChatOptions options, bool streaming) =>
        streaming
            ? await chat.GetStreamingResponseAsync("Otwórz skrzynkę B.", options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Otwórz skrzynkę B.", options, Ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Declarations_only_unknown_tool_returns_to_the_application_after_one_round(bool streaming)
    {
        await using var server = new FaultyProvider(
            streaming ? FaultyReply.Stream(Fixture("anthropic-thinking-tool.sse"), "text/event-stream") : FaultyReply.Body(Fixture("anthropic-thinking-tool.json")),
            FaultyReply.Body(Fixture("anthropic-web-search.json")));
        await using var host = Host(server);
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("lookup_company", "Dane firmy.", Schema)] };

        var response = await CallAsync(host.GetRequiredService<IZiarno>().Chat("czat"), options, streaming);

        Assert.Single(server.Requests);
        var call = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.False(call.InformationalOnly);
        Assert.DoesNotContain(response.Messages.SelectMany(m => m.Contents), c => c is FunctionResultContent);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
    }

    [Fact]
    public async Task Declarations_only_known_tool_takes_one_round()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-thinking-tool.json")));
        await using var host = Host(server);
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.", Schema)] };

        var response = await CallAsync(host.GetRequiredService<IZiarno>().Chat("czat"), options, streaming: false);

        Assert.Single(server.Requests);
        Assert.Equal("otworz_skrzynke", Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Name);
    }

    [Fact]
    public async Task With_an_invocable_tool_an_unknown_call_gets_a_reply_and_another_round()
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-thinking-tool.json")),
            FaultyReply.Body(Fixture("anthropic-web-search.json")));
        await using var host = Host(server);
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create((string nip) => "Firma testowa", "lookup_company", "Dane firmy.")],
        };

        var response = await CallAsync(host.GetRequiredService<IZiarno>().Chat("czat"), options, streaming: false);

        Assert.Equal(2, server.Requests.Count);
        var result = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Contains("not found", result.Result?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tool_result", server.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declarations_only_in_Fail_mode_unknown_tool_ends_the_turn_with_an_exception()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-thinking-tool.json")));
        await using var host = Host(server, ToolErrorMode.Fail);
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("lookup_company", "Dane firmy.", Schema)] };

        var error = await Assert.ThrowsAsync<ToolCallException>(
            () => CallAsync(host.GetRequiredService<IZiarno>().Chat("czat"), options, streaming: false));

        Assert.Equal(ToolCallFailure.Unknown, error.Reason);
        Assert.Single(server.Requests);
    }
}

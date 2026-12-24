using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A call from a turn that Anthropic answers in several segments (<c>pause_turn</c>) reaches the application only when the whole turn is
/// finished. The segments are recordings; a test changes only their stop reason.
/// </summary>
public sealed class UnconfirmedAnthropicCallTests
{
    private const string Tool = "otworz_skrzynke";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>The recorded turn with a complete call and the given stop reason (null: without one).</summary>
    private static FaultyReply Call(bool streaming, string? stopReason) => streaming
        ? FaultyReply.Stream(Fixture("anthropic-thinking-tool.sse").Replace(
            "\"stop_reason\":\"tool_use\"", $"\"stop_reason\":{Json(stopReason)}", StringComparison.Ordinal))
        : Body("anthropic-thinking-tool.json", stopReason);

    /// <summary>A recorded turn without a call.</summary>
    private static FaultyReply Text(bool streaming, string stopReason) => streaming
        ? FaultyReply.Stream(Fixture("anthropic-text.sse").Replace(
            "\"stop_reason\":\"end_turn\"", $"\"stop_reason\":{Json(stopReason)}", StringComparison.Ordinal))
        : Body("anthropic-pause-web-search.json", stopReason);

    private static FaultyReply Body(string name, string? stopReason)
    {
        var root = JsonNode.Parse(Fixture(name))!;
        root["stop_reason"] = stopReason;
        return FaultyReply.Body(root.ToJsonString());
    }

    private static string Json(string? value) => value is null ? "null" : $"\"{value}\"";

    private static async Task<(LlmException? Error, List<ChatResponseUpdate> Updates, int Runs, decimal OutputTokens, int Requests)> AskAsync(
        bool streaming, bool declarationOnly, int maxPauses, params FaultyReply[] replies)
    {
        await using var server = new FaultyProvider([.. replies, FaultyReply.Status(500)]);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new()
            {
                Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture",
                Settings = { ["MaxPauseContinuations"] = maxPauses.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var runs = 0;
        var tool = AIFunctionFactory.Create((string? litera = null) => { runs++; return "ok"; }, Tool, "Opens a box.");
        var options = new ChatOptions { Tools = [declarationOnly ? tool.AsDeclarationOnly() : tool] };
        var chat = host.GetRequiredService<IZiarno>().Chat();
        List<ChatResponseUpdate> updates = [];
        LlmException? error = null;
        using var usage = UsageScope.Begin();
        try
        {
            if (streaming)
            {
                await foreach (var update in chat.GetStreamingResponseAsync("Open box B.", options, Ct))
                {
                    updates.Add(update);
                }
            }
            else
            {
                updates.AddRange((await chat.GetResponseAsync("Open box B.", options, Ct)).ToChatResponseUpdates());
            }
        }
        catch (LlmException ex)
        {
            error = ex;
        }

        return (error, updates, runs, usage.Records.Sum(r => r.OutputTokens), server.Bodies.Count);
    }

    private static List<FunctionCallContent> Calls(IEnumerable<ChatResponseUpdate> updates) =>
        [.. updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>()];

    [Theory, InlineData(true), InlineData(false)]
    public async Task Call_from_an_earlier_segment_is_withheld_when_a_later_one_is_cut_off(bool streaming)
    {
        var (error, updates, _, output, requests) = await AskAsync(
            streaming, declarationOnly: true, maxPauses: 5, Call(streaming, "pause_turn"), Text(streaming, "max_tokens"));

        Assert.Equal(2, requests);
        Assert.Empty(Calls(updates));
        Assert.Equal(LlmErrorKind.OutputTruncated, error?.Kind);
        Assert.True(output > 0);
    }

    [Fact]
    public async Task Continuation_after_a_fallback_in_a_later_segment_sends_what_the_final_turn_keeps()
    {
        // Three segments: the recorded thinking and call, the documented fallback block with the recorded answer, and a recorded text.
        var fallback = JsonNode.Parse(Fixture("anthropic-pause-web-search.json"))!;
        fallback["content"]!.AsArray().Insert(0, JsonNode.Parse(
            """{"type":"fallback","from":{"model":"claude-fable-5-2"},"to":{"model":"claude-opus-5-6"},"trigger":{"type":"refusal","category":"cyber"}}"""));
        await using var server = new FaultyProvider(Call(false, "pause_turn"), FaultyReply.Body(fallback.ToJsonString()), Text(false, "end_turn"));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture" };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Open box B.", cancellationToken: Ct);

        static List<string?> Sent(string body) =>
            [.. JsonNode.Parse(body)!["messages"]!.AsArray().Last(m => (string?)m!["role"] == "assistant")!["content"]!.AsArray().Select(b => (string?)b!["type"])];
        Assert.Equal(3, server.Bodies.Count);
        Assert.Contains("thinking", Sent(server.Bodies[1]));
        var continued = Sent(server.Bodies[2]);
        Assert.DoesNotContain("thinking", continued);
        Assert.DoesNotContain("tool_use", continued);
        var replay = AnthropicParser.ReplayBlocks([.. JsonNode.Parse(Fixture("anthropic-thinking-tool.json"))!["content"]!.AsArray()
            .Concat(fallback["content"]!.AsArray()).Select(b => b!.AsObject())]);
        Assert.Equal(replay.Select(b => (string?)b!["type"]), continued);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Call_of_a_paused_turn_that_is_not_continued_does_not_run(bool streaming, bool declarationOnly)
    {
        var (error, updates, runs, _, requests) = await AskAsync(streaming, declarationOnly, maxPauses: 0, Call(streaming, "pause_turn"));

        Assert.Equal(1, requests);
        Assert.Equal(0, runs);
        Assert.Empty(Calls(updates));
        Assert.Equal(LlmErrorKind.OutputTruncated, error?.Kind);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "something_new")]
    [InlineData(false, null)]
    [InlineData(false, "something_new")]
    public async Task Call_without_a_stop_reason_that_confirms_it_does_not_run(bool streaming, string? stopReason)
    {
        var (error, updates, runs, _, _) = await AskAsync(streaming, declarationOnly: false, maxPauses: 5, Call(streaming, stopReason));

        Assert.Equal(0, runs);
        Assert.Empty(Calls(updates));
        Assert.Equal(LlmErrorKind.ServerError, error?.Kind);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Refused_call_is_only_information_for_the_application(bool streaming)
    {
        var (error, updates, _, _, _) = await AskAsync(streaming, declarationOnly: true, maxPauses: 5, Call(streaming, "refusal"));

        Assert.Null(error);
        Assert.True(Assert.Single(Calls(updates)).InformationalOnly);
        var response = updates.ToChatResponse();
        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);

        // The next request still replays the recorded turn, together with the signature that only the record has.
        var settings = new AnthropicSettings(
            "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
            PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));
        var request = AnthropicRequest.Build(
            [new(ChatRole.User, "Open box B."), .. response.Messages, new(ChatRole.User, "Thank you.")],
            new() { ModelId = "claude-haiku-5-5" }, settings, stream: false, useFallback: false).ToJsonString();
        Assert.Contains("\"signature\":\"CAQS", request, StringComparison.Ordinal);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Call_after_a_continued_pause_runs_once(bool streaming)
    {
        var (_, _, runs, _, requests) = await AskAsync(
            streaming, declarationOnly: false, maxPauses: 5, Text(streaming, "pause_turn"), Call(streaming, "tool_use"));

        Assert.Equal(1, runs);
        Assert.Equal(3, requests);   // the last one carries the tool result
    }
}

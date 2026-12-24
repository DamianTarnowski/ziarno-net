using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The web search signal: a provider-side search is a <see cref="WebSearchToolCallContent"/> from Microsoft.Extensions.AI. It carries the
/// queries, also without citations, in the response and in stream updates, and survives history serialization. Replaying the turn in the
/// next round sends the provider exactly the same request as without this content. Recordings: Gemini 3.8 Flash on Vertex (searched for
/// a tax ID and called a tool right away, without sources), Gemini with citations and Claude Haiku with search (Fixtures).
/// </summary>
public sealed class WebSearchSignalTests
{
    private const string GeminiModel = "gemini-3.8-flash";
    private const string ClaudeModel = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static readonly AnthropicSettings ClaudeSettings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    /// <summary>The only stream chunk of the recording without sources: the same response object as without streaming.</summary>
    private static string NoSourcesChunk() =>
        Fixture("gemini-search-queries-no-sources.sse").Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n').Single(l => l.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];

    private static async Task<List<ChatResponseUpdate>> GeminiStreamAsync(string sse)
    {
        var state = new GeminiStreamState("vertex", GeminiModel);
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "vertex", GeminiModel, Ct))
        {
            updates.AddRange(state.Apply(data));
        }

        updates.Add(state.Complete());
        return updates;
    }

    [Fact]
    public async Task Gemini_stream_search_without_sources_gives_the_queries_before_the_end_of_the_response()
    {
        var updates = await GeminiStreamAsync(Fixture("gemini-search-queries-no-sources.sse"));

        // The signal is in the chunk with the search, before the last update (usage, finish reason, turn record).
        var signal = Assert.Single(updates.SelectMany(u => u.Contents).OfType<WebSearchToolCallContent>());
        Assert.Equal(["Krajowa Izba Rozliczeniowa SA NIP"], signal.Queries);
        Assert.StartsWith(GeminiParser.SearchCallPrefix, signal.CallId, StringComparison.Ordinal);
        Assert.DoesNotContain(updates[^1].Contents, c => c is WebSearchToolCallContent);

        var message = Assert.Single(updates.ToChatResponse().Messages);
        var search = Assert.Single(message.Contents.OfType<WebSearchToolCallContent>());
        Assert.Equal(["Krajowa Izba Rozliczeniowa SA NIP"], search.Queries);
        Assert.Equal("lookup_company", Assert.Single(message.Contents.OfType<FunctionCallContent>()).Name);
        Assert.DoesNotContain(message.Contents, c => c.Annotations?.Count > 0);   // no sources: the signal does not depend on citations
    }

    [Fact]
    public void Gemini_without_streaming_search_without_sources_and_with_citations()
    {
        using var noSources = JsonDocument.Parse(NoSourcesChunk());
        var first = GeminiParser.Parse(noSources.RootElement, "vertex", GeminiModel);
        var search = Assert.Single(first.Messages[0].Contents.OfType<WebSearchToolCallContent>());
        Assert.Equal(["Krajowa Izba Rozliczeniowa SA NIP"], search.Queries);
        Assert.Equal(GeminiParser.SearchCallPrefix + "KLb2aoSBA6K-usEPuqaroAs", search.CallId);

        using var cited = JsonDocument.Parse(Fixture("gemini-google-search.json"));
        var second = GeminiParser.Parse(cited.RootElement, "vertex", GeminiModel);
        Assert.Equal(
            ["kurs sredni EUR NBP tabela A dzisiaj aktualny", "api nbp pl api exchangerates rates a eur"],
            Assert.Single(second.Messages[0].Contents.OfType<WebSearchToolCallContent>()).Queries);
        Assert.Contains(second.Messages[0].Contents, c => c.Annotations?.OfType<CitationAnnotation>().Any() == true);
    }

    [Fact]
    public async Task Gemini_signal_survives_history_serialization_and_the_next_round_sends_the_same_request()
    {
        var response = (await GeminiStreamAsync(Fixture("gemini-search-queries-no-sources.sse"))).ToChatResponse();
        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());

        var json = JsonSerializer.Serialize(response.Messages, AIJsonUtilities.DefaultOptions);
        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(json, AIJsonUtilities.DefaultOptions)!;
        var search = Assert.Single(restored.SelectMany(m => m.Contents).OfType<WebSearchToolCallContent>());
        Assert.Equal(["Krajowa Izba Rozliczeniowa SA NIP"], search.Queries);

        // The same history with and without the signal (before and after serialization) gives an identical request in the next round.
        List<ChatMessage> Turn(IEnumerable<ChatMessage> assistant) =>
        [
            new(ChatRole.User, "Sprawdź NIP Krajowej Izby Rozliczeniowej."),
            .. assistant,
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "{\"nip\":\"5260300517\"}")]),
        ];
        var options = new ChatOptions { ModelId = GeminiModel, Tools = [new HostedWebSearchTool()] };
        var withSignal = GeminiRequest.Build(Turn(response.Messages), options, "vertex");
        var afterJson = GeminiRequest.Build(Turn(restored), options, "vertex");
        var without = GeminiRequest.Build(Turn(response.Messages.Select(WithoutSearch)), options, "vertex");
        Assert.Equal(without.ToJsonString(), withSignal.ToJsonString());
        Assert.Equal(without.ToJsonString(), afterJson.ToJsonString());
    }

    [Fact]
    public void Claude_without_streaming_server_tool_use_gives_the_query_and_the_replay_is_unchanged()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-web-search.json"));
        var response = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", ClaudeModel);

        var search = Assert.Single(response.Messages[0].Contents.OfType<WebSearchToolCallContent>());
        Assert.Equal("srvtoolu_013QrbijVQYyon8gHXY24PDm", search.CallId);
        var query = Assert.Single(search.Queries!);
        Assert.StartsWith("aktualny kurs EUR NBP", query, StringComparison.Ordinal);

        List<ChatMessage> Turn(IEnumerable<ChatMessage> assistant) =>
            [new(ChatRole.User, "Jaki jest kurs EUR?"), .. assistant, new(ChatRole.User, "A wczoraj?")];
        var options = new ChatOptions { ModelId = ClaudeModel, Tools = [new HostedWebSearchTool()] };
        var withSignal = AnthropicRequest.Build(Turn(response.Messages), options, ClaudeSettings, stream: true, useFallback: false);
        var without = AnthropicRequest.Build(Turn(response.Messages.Select(WithoutSearch)), options, ClaudeSettings, stream: true, useFallback: false);
        Assert.Equal(without.ToJsonString(), withSignal.ToJsonString());
    }

    [Fact]
    public async Task Claude_stream_gives_the_signal_at_the_start_of_the_block_and_the_query_after_its_end()
    {
        // Recorded in November 2026, claude-haiku-5-5 with web_search.
        string? messageId = null;
        AnthropicStreamState? state = null;
        state = new AnthropicStreamState("anthropic", ClaudeModel, () => messageId ??= state!.Segment.Id ?? "x");
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Fixture("anthropic-web-search-stream.sse")));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "anthropic", ClaudeModel, Ct))
        {
            updates.AddRange(state.Apply(data));
        }

        var signals = updates.Select((u, i) => (Index: i, Search: u.Contents.OfType<WebSearchToolCallContent>().SingleOrDefault()))
            .Where(s => s.Search is not null).ToList();
        Assert.Equal(2, signals.Count);
        Assert.Null(signals[0].Search!.Queries);                                       // start of the block, before the query
        Assert.Equal("Krajowa Izba Rozliczeniowa S.A. NIP", Assert.Single(signals[1].Search!.Queries!));
        Assert.Equal(signals[0].Search!.CallId, signals[1].Search!.CallId);
        var firstText = updates.FindIndex(u => u.Contents.Any(c => c is TextContent { Text.Length: > 0 }));
        Assert.True(signals[0].Index < firstText, $"signal {signals[0].Index}, first text {firstText}");

        var message = Assert.Single(updates.ToChatResponse().Messages);
        var merged = Assert.Single(message.Contents.OfType<WebSearchToolCallContent>());   // MEAI merges by CallId
        Assert.Equal(["Krajowa Izba Rozliczeniowa S.A. NIP"], merged.Queries);
        Assert.Contains(message.Contents, c => c.Annotations?.OfType<CitationAnnotation>().Any() == true);
    }

    [Fact]
    public async Task Gemini_through_the_whole_pipeline_with_tool_declarations_is_one_round_with_the_signal()
    {
        await using var server = new FaultyProvider(FaultyReply.Stream(Fixture("gemini-search-queries-no-sources.sse"), "text/event-stream"));
        await using var host = GeminiHost(server);
        var options = new ChatOptions
        {
            Tools =
            [
                new HostedWebSearchTool(),
                AIFunctionFactory.CreateDeclaration("lookup_company", "Dane firmy po NIP.", JsonDocument.Parse(
                    """{"type":"object","properties":{"nip":{"type":"string"}},"required":["nip"]}""").RootElement),
            ],
        };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat("czat").GetStreamingResponseAsync("Sprawdź NIP KIR.", options, Ct))
        {
            updates.Add(update);
        }

        var response = updates.ToChatResponse();
        Assert.Single(server.Requests);
        Assert.Equal(["Krajowa Izba Rozliczeniowa SA NIP"], Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<WebSearchToolCallContent>()).Queries);
        Assert.Equal("lookup_company", Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Name);
        Assert.DoesNotContain(response.Messages.SelectMany(m => m.Contents), c => c is FunctionResultContent);
    }

    private static ServiceProvider GeminiHost(FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, Endpoint = server.Url + "v1beta", ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["flash"] = new() { Provider = "gemini", Model = GeminiModel };
            o.Tasks["czat"] = new() { Model = "flash", EmptyTurnNudge = "" };
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static ChatMessage WithoutSearch(ChatMessage message)
    {
        var copy = message.Clone();
        copy.Contents = [.. message.Contents.Where(c => c is not WebSearchToolCallContent)];
        return copy;
    }
}

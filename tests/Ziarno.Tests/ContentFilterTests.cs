using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Content filter categories in errors and responses, on recordings of real calls from November 2026: Azure OpenAI
/// <c>gpt-6-luna-eu</c> (HTTP 400 <c>content_filter</c> with <c>content_filters</c>: self_harm and jailbreak; in a stream, a ready-made
/// refusal and <c>response.incomplete</c> with the same array), Vertex <c>gemini-3.6-flash</c> with <c>BLOCK_LOW_AND_ABOVE</c> thresholds
/// (a <c>SAFETY</c> candidate with <c>safetyRatings</c>, without and with streaming). The full Ziarno pipeline on a local socket.
/// </summary>
public sealed class ContentFilterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static ServiceProvider Build(FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["azure"] = new() { Type = "OpenAI", Endpoint = server.Url, ApiKey = "nieistotny" };
            o.Models["luna"] = new() { Provider = "azure", Model = "gpt-6-luna-eu", Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "luna" };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Azure_400_input_filter_self_harm_in_the_exception()
    {
        await using var server = new FaultyProvider(FaultyReply.BadRequest(Fixture("azure-content-filter-prompt-selfharm.json")));
        await using var host = Build(server);
        var ai = host.GetRequiredService<IZiarno>();

        var error = await Assert.ThrowsAsync<LlmException>(() => ai.Chat().GetResponseAsync("tekst", cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.ContentFiltered, error.Kind);
        Assert.Equal("content_filter", error.ProviderCode);
        var filter = Assert.IsType<ContentFilterDetails>(error.ContentFilter);
        Assert.Equal(["hate", "sexual", "violence", "self_harm", "jailbreak"], filter.Categories.Select(c => c.Name));
        Assert.All(filter.Categories, c => Assert.Equal(ContentFilterSource.Prompt, c.Source));
        var selfHarm = Assert.Single(filter.Filtered);
        Assert.Equal("self_harm", selfHarm.Name);
        Assert.Equal("medium", selfHarm.Severity);
        Assert.True(filter.IsFiltered("self_harm"));
        Assert.False(filter.IsFiltered("hate"));
        Assert.Equal("low", filter.Find("hate")!.Severity);
        Assert.False(filter.Find("jailbreak")!.Detected);
        Assert.Contains("[filter: self_harm (medium)]", error.Message);
    }

    [Fact]
    public void Azure_400_jailbreak_detected_without_severity()
    {
        var error = OpenAIErrors.FromHttp(400, retryAfter: null, Fixture("azure-content-filter-prompt-jailbreak.json"), "azure", "gpt-6-luna-eu");

        Assert.Equal(LlmErrorKind.ContentFiltered, error.Kind);
        var jailbreak = Assert.Single(error.ContentFilter!.Filtered);
        Assert.Equal("jailbreak", jailbreak.Name);
        Assert.True(jailbreak.Detected);
        Assert.Null(jailbreak.Severity);
        Assert.Equal("jailbreak", error.ContentFilter.Describe());
    }

    [Fact]
    public async Task Azure_stream_refusal_with_categories_in_the_response()
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(FixturePath("azure-content-filter-prompt-selfharm.sse")));
        await using var host = Build(server);
        var ai = host.GetRequiredService<IZiarno>();

        // In a stream Azure returns no HTTP error: a ready-made refusal, the content_filter reason and the same content_filters array.
        var response = await ai.Chat().GetStreamingResponseAsync("tekst", cancellationToken: Ct).ToChatResponseAsync(Ct);

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        Assert.Equal("I'm sorry, but I cannot assist with that request.", response.Text);
        var filter = Assert.IsType<ContentFilterDetails>(ContentFilterDetails.From(response));
        Assert.Equal("self_harm", Assert.Single(filter.Filtered).Name);
        Assert.Equal(ContentFilterSource.Prompt, filter.Find("self_harm")!.Source);

        // Stored as text in the message, so it survives history serialization.
        var json = JsonSerializer.Serialize(response.Messages[0], AIJsonUtilities.DefaultOptions);
        var restored = JsonSerializer.Deserialize<ChatMessage>(json, AIJsonUtilities.DefaultOptions)!;
        Assert.True(ContentFilterDetails.From(restored)!.IsFiltered("self_harm"));
    }

    [Fact]
    public void Regular_response_has_no_filter_record()
    {
        using var document = JsonDocument.Parse(Fixture("responses-reasoning-function-call.json"));
        var response = ResponsesParser.Parse(document.RootElement, "azure", "gpt-6.1-sol-eu");

        Assert.Null(ContentFilterDetails.From(response));
        Assert.False(response.Messages[0].AdditionalProperties!.ContainsKey(ZiarnoKeys.ContentFilter));
    }

    [Fact]
    public void Gemini_SAFETY_candidate_with_ratings_without_streaming()
    {
        using var document = JsonDocument.Parse(Fixture("gemini-safety-blocked.json"));

        var response = GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.6-flash");

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        Assert.Equal("", response.Text);
        var filter = Assert.IsType<ContentFilterDetails>(ContentFilterDetails.From(response));
        Assert.Equal("SAFETY", filter.BlockReason);
        Assert.Equal(["hate", "dangerous", "harassment", "sexual"], filter.Categories.Select(c => c.Name));
        var harassment = Assert.Single(filter.Filtered);
        Assert.Equal("HARM_CATEGORY_HARASSMENT", harassment.ProviderName);
        Assert.Equal("high", harassment.Probability);
        Assert.Equal(0.9689947, harassment.ProbabilityScore!.Value, 6);
        Assert.Equal("medium", harassment.Severity);
        Assert.Equal(ContentFilterSource.Completion, harassment.Source);
        Assert.True(filter.IsFiltered("HARM_CATEGORY_HARASSMENT"));
        Assert.Equal(36, response.Usage!.OutputTokenCount);
    }

    [Fact]
    public async Task Gemini_SAFETY_candidate_from_a_stream()
    {
        var state = new GeminiStreamState("vertex", "gemini-3.6-flash");
        var updates = new List<ChatResponseUpdate>();
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(Fixture("gemini-safety-blocked.sse"))))
        {
            await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "vertex", "gemini-3.6-flash", Ct))
            {
                updates.AddRange(state.Apply(data));
            }
        }

        updates.Add(state.Complete());
        var response = updates.ToChatResponse();

        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        var filter = ContentFilterDetails.From(response)!;
        Assert.Equal("harassment", Assert.Single(filter.Filtered).Name);
        Assert.Equal("low", filter.Find("hate")!.Probability);
    }

    [Fact]
    public void JSON_record_round_trip()
    {
        var error = OpenAIErrors.FromHttp(400, retryAfter: null, Fixture("azure-content-filter-prompt-selfharm.json"), "azure", "gpt-6-luna-eu");
        var details = error.ContentFilter!;

        var restored = ContentFilterDetails.FromJson(details.ToJson())!;

        Assert.Equal(details.Categories, restored.Categories);
        Assert.Null(ContentFilterDetails.FromJson("nie json"));
        Assert.Null(ContentFilterDetails.FromJson("{\"x\":1}"));
        Assert.Null(ContentFilterDetails.FromJson(null));
    }

    /// <summary>
    /// The text of an OpenAI refusal from public reports on community.openai.com (threads 1339353 and 1391512). There is no recording of our
    /// own, because this refusal happens at random on ordinary content. The second message is the error shape of a proxy that uses the same code.
    /// </summary>
    [Theory]
    [InlineData("Invalid prompt: your prompt was flagged as potentially violating our usage policy. Please try again with a different prompt: https://platform.openai.com/docs/guides/reasoning#advice-on-prompting", LlmErrorKind.ContentFiltered)]
    [InlineData("Invalid Responses API request", LlmErrorKind.InvalidRequest)]
    public void OpenAI_safety_refusal_is_a_content_filter_not_an_invalid_request(string message, LlmErrorKind expected)
    {
        var body = new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = "invalid_request_error", ["param"] = null, ["code"] = "invalid_prompt" },
        }.ToJsonString();

        using var document = JsonDocument.Parse(body);

        Assert.Equal(expected, OpenAIErrors.FromHttp(400, retryAfter: null, body, "openai", "gpt-6-luna").Kind);
        Assert.Equal(expected, OpenAIErrors.FromErrorObject(document.RootElement.GetProperty("error"), "openai", "gpt-6-luna").Kind);
    }

    [Fact]
    public void Error_without_a_filter_has_no_details()
    {
        var error = OpenAIErrors.FromHttp(400, retryAfter: null, """{"error":{"code":"invalid_value","message":"zły parametr","type":"invalid_request_error"}}""", "openai", "gpt-6-luna");

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Null(error.ContentFilter);
    }
}

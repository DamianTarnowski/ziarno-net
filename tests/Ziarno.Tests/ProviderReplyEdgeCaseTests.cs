using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Batch;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

#pragma warning disable ZIARNO006

namespace Ziarno.Tests;

/// <summary>
/// Replies that providers and gateways send in rare cases: half of an emoji, an unknown finish reason, a 200 body that is no answer, an error
/// without the event prefix. The bodies are recordings with the one field in question changed.
/// </summary>
public sealed class ProviderReplyEdgeCaseTests
{
    private const string HalfEmoji = "\\ud83d";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AnthropicSettings Claude = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "k", "2023-06-01",
        PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 3,
        TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    private static readonly ChatCompletionsSettings Compatible = ChatCompletionsSettings.From(new ProviderContext("p",
        new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "https://example.com/v1", ApiKey = "k" }, new ServiceCollection().BuildServiceProvider()));

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static string Changed(string name, string from, string to)
    {
        var text = Fixture(name);
        Assert.Contains(from, text, StringComparison.Ordinal);
        return text.Replace(from, to, StringComparison.Ordinal);
    }

    private static ServiceProvider Host(string type, FaultyProvider upstream, string model)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = type, Endpoint = upstream.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["m"] = new() { Provider = "p", Model = model };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddOpenAI().AddAnthropic().AddGoogle();
        return services.BuildServiceProvider();
    }

    private static async Task<ChatResponse> AskAsync(FaultyProvider upstream, string type, string model, bool streaming)
    {
        using var host = Host(type, upstream, model);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        return streaming ? await chat.GetStreamingResponseAsync("x", cancellationToken: Ct).ToChatResponseAsync(Ct) : await chat.GetResponseAsync("x", cancellationToken: Ct);
    }

    [Theory]
    [InlineData("""{"code":"slow_down","message":"m"}""", LlmErrorKind.RateLimited)]
    [InlineData("""{"code":"too_many_requests","message":"m"}""", LlmErrorKind.RateLimited)]
    [InlineData("""{"code":"429","message":"m"}""", LlmErrorKind.RateLimited)]
    [InlineData("""{"code":null,"type":"rate_limit_error","message":"m"}""", LlmErrorKind.RateLimited)]
    [InlineData("""{"code":"service_unavailable","message":"m"}""", LlmErrorKind.Unavailable)]
    [InlineData("""{"code":"internal_server_error","message":"m"}""", LlmErrorKind.ServerError)]
    [InlineData("""{"type":"error","code":null,"message":"m"}""", LlmErrorKind.ServerError)]
    [InlineData("""{"code":"a_new_code","message":"m"}""", LlmErrorKind.Unknown)]
    public void Error_codes_without_an_HTTP_status_decide_about_retries(string json, LlmErrorKind expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, OpenAIErrors.FromErrorObject(document.RootElement, "openai", "gpt-6-luna").Kind);
    }

    [Fact]
    public void Half_of_an_emoji_in_one_batch_result_does_not_lose_the_others()
    {
        var openAi = OpenAIBatchProvider.ParseResults(Changed("batch-openai-output.jsonl", "\"Warszawa\"", $"\"Warszawa{HalfEmoji}\""), "openai", "gpt-6-luna").ToList();
        Assert.Equal(3, openAi.Count);
        Assert.All(openAi, r => Assert.Equal(BatchItemOutcome.Succeeded, r.Outcome));
        Assert.Equal("Warszawa\ufffd", openAi.Single(r => r.CustomId == "stolica").Response!.Text);

        var claude = AnthropicBatchProvider.ParseResults(Changed("batch-anthropic-results.jsonl", "\"Warszawa\"", $"\"Warszawa{HalfEmoji}\""), "anthropic", "claude-haiku-5-5").ToList();
        Assert.Equal(4, claude.Count);
        Assert.Equal("Warszawa\ufffd", claude.Single(r => r.CustomId == "stolica").Response!.Text);
    }

    [Fact]
    public void A_batch_result_of_an_unexpected_shape_is_one_failed_item()
    {
        var broken = Changed("batch-anthropic-results.jsonl", "[{\"type\":\"text\",\"text\":\"Warszawa\"}]", "\"Warszawa\"");
        var results = AnthropicBatchProvider.ParseResults(broken, "anthropic", "claude-haiku-5-5").ToList();
        Assert.Equal(4, results.Count);
        var failed = results.Single(r => r.CustomId == "stolica");
        Assert.Equal(BatchItemOutcome.Failed, failed.Outcome);
        Assert.Equal(LlmErrorKind.ServerError, failed.Error!.Kind);
        Assert.Equal("Niebieskie", results.Single(r => r.CustomId == "kolor").Response!.Text);
    }

    [Theory]
    [InlineData(OpenAICompatibleProvider.Type)]
    [InlineData(OpenAIProvider.OpenAIType)]
    [InlineData(AnthropicProvider.Type)]
    public async Task Half_of_an_emoji_in_an_error_body_keeps_the_status_and_the_message(string type)
    {
        await using var upstream = new FaultyProvider(FaultyReply.Status(400, "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"bad " + HalfEmoji + "\"}}"));
        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(upstream, type, "test-model", streaming: false));
        Assert.Equal((LlmErrorKind.InvalidRequest, 400), (error.Kind, error.StatusCode));
        Assert.Contains("bad \ufffd", error.ProviderMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Parts_of_a_reasoning_summary_are_separate_paragraphs_in_a_stream()
    {
        var state = new ResponsesStreamState("openai", "gpt-6.1-sol");
        var text = string.Concat(new[] { ("rs_1", 0, "**Plan**"), ("rs_1", 0, " first"), ("rs_1", 1, "**Check**"), ("rs_2", 0, "Next") }
            .SelectMany(d => state.Apply(new JsonObject
            {
                ["type"] = "response.reasoning_summary_text.delta", ["item_id"] = d.Item1, ["summary_index"] = d.Item2, ["delta"] = d.Item3,
            }.ToJsonString()))
            .SelectMany(u => u.Contents).OfType<TextReasoningContent>().Select(r => r.Text));
        Assert.Equal("**Plan** first\n\n**Check**Next", text);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/event-stream")]
    public async Task An_error_sent_as_plain_JSON_in_a_stream_reaches_the_application(string mediaType)
    {
        await using var google = new FaultyProvider(FaultyReply.Body("""
            {
              "error": { "code": 503, "message": "The model is overloaded.", "status": "UNAVAILABLE" }
            }
            """, mediaType));
        using var host = Host(GoogleProvider.GeminiApiType, google, "gemini-3.8-flash");
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct).ToChatResponseAsync(Ct));
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Contains("overloaded", error.Message, StringComparison.Ordinal);

        await using var claude = new FaultyProvider(FaultyReply.Body("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", mediaType));
        var overloaded = await Assert.ThrowsAsync<LlmException>(() => AskAsync(claude, AnthropicProvider.Type, "claude-haiku-5-5", streaming: true));
        Assert.Contains("Overloaded", overloaded.Message, StringComparison.Ordinal);
        Assert.NotEqual(LlmErrorKind.InvalidRequest, overloaded.Kind);
    }

    /// <summary>A gateway that does not stream sends the whole response, or without <c>alt=sse</c> an array of its parts.</summary>
    [Theory]
    [InlineData("gemini-function-call.json", false)]
    [InlineData("gemini-function-call.json", true)]
    [InlineData("gemini-text-after-limit.json", false)]
    public async Task A_whole_Gemini_answer_instead_of_a_stream_is_a_regular_response(string recording, bool array)
    {
        await using var upstream = new FaultyProvider(FaultyReply.Body(array ? "[" + Fixture(recording) + "]" : Fixture(recording)));
        using var host = Host(GoogleProvider.GeminiApiType, upstream, "gemini-3.8-flash");
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}}}""");
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Opens a box.", schema.RootElement.Clone())] };
        var streamed = await host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", options, Ct).ToChatResponseAsync(Ct);

        using var document = JsonDocument.Parse(Fixture(recording));
        var whole = GeminiParser.Parse(document.RootElement, "p", "gemini-3.8-flash", preserveUsagePresence: true);
        Assert.Equal(whole.Text, streamed.Text);
        Assert.Equal(whole.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Name),
            streamed.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Name));
        Assert.Equal((whole.Usage!.InputTokenCount, whole.Usage.OutputTokenCount), (streamed.Usage!.InputTokenCount, streamed.Usage.OutputTokenCount));
        Assert.Equal(whole.FinishReason, streamed.FinishReason);
    }

    /// <summary>The parts of a recorded stream in one JSON array: the usage from the last one is known although the caller stops at the first.</summary>
    [Fact]
    public async Task Usage_of_a_whole_Gemini_answer_is_exact_when_the_caller_stops_at_its_first_part()
    {
        var parts = Fixture("gemini-text-after-tools.sse").Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].Trim()).ToList();
        Assert.True(parts.Count > 1);
        await using var upstream = new FaultyProvider(FaultyReply.Body("[" + string.Join(",", parts) + "]"));
        using var host = Host(GoogleProvider.GeminiApiType, upstream, "gemini-3.8-flash");
        using var usage = UsageScope.Begin();

        await foreach (var _ in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct))
        {
            break;
        }

        var last = JsonNode.Parse(parts[^1])!["usageMetadata"]!;
        var record = Assert.Single(usage.Records);
        Assert.Equal(last["promptTokenCount"]!.GetValue<long>(), record.InputTokens);
        Assert.Equal((last["candidatesTokenCount"]?.GetValue<long>() ?? 0) + (last["thoughtsTokenCount"]?.GetValue<long>() ?? 0), record.OutputTokens);
    }

    /// <summary>The recorded message without its content: the reported tokens are charged once, not next to an estimate of the same request.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, true, true)]
    public async Task An_unusable_Claude_answer_is_charged_for_the_usage_it_reports(bool streaming, bool errorObject, bool asEvent = false)
    {
        var message = JsonNode.Parse(Fixture("anthropic-thinking-tool.json"))!.AsObject();
        message.Remove("content");
        if (errorObject)
        {
            message["error"] = new JsonObject { ["type"] = "api_error", ["message"] = "Failed" };
        }

        if (asEvent) message["type"] = "error";
        await using var upstream = new FaultyProvider(asEvent
            ? FaultyReply.Body("event: error\ndata: " + message.ToJsonString() + "\n\n", "text/event-stream")
            : FaultyReply.Body(message.ToJsonString()));
        var sink = new Records();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = AnthropicProvider.Type, Endpoint = upstream.Url, ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        await Assert.ThrowsAsync<LlmException>(() => streaming
            ? chat.GetStreamingResponseAsync("x", cancellationToken: Ct).ToChatResponseAsync(Ct) : chat.GetResponseAsync("x", cancellationToken: Ct));

        var usage = message["usage"]!;
        var record = Assert.Single(sink.All, r => r.Cost > 0);
        Assert.Equal((usage["input_tokens"]!.GetValue<long>() + usage["cache_read_input_tokens"]!.GetValue<long>(), usage["output_tokens"]!.GetValue<long>()),
            (record.InputTokens, record.OutputTokens));
    }

    /// <summary>A gateway that puts a refusal into a 200 response: nothing was generated, so there is nothing to charge or to estimate.</summary>
    [Theory]
    [InlineData(false, "", false)]
    [InlineData(true, "", false)]
    [InlineData(true, "", true)]
    [InlineData(false, ",\"usage\":{\"input_tokens\":0,\"output_tokens\":0}", false)]
    [InlineData(true, ",\"usage\":{\"input_tokens\":0,\"output_tokens\":0}", true)]
    public async Task A_refusal_in_a_successful_Claude_response_costs_nothing(bool streaming, string usage, bool asEvent)
    {
        var refusal = "{\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}" + usage + "}";
        await using var upstream = new FaultyProvider(asEvent
            ? FaultyReply.Body("event: error\ndata: " + refusal + "\n\n", "text/event-stream") : FaultyReply.Body(refusal));
        var sink = new Records();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = AnthropicProvider.Type, Endpoint = upstream.Url, ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var error = await Assert.ThrowsAsync<LlmException>(() => streaming
            ? chat.GetStreamingResponseAsync("x", cancellationToken: Ct).ToChatResponseAsync(Ct) : chat.GetResponseAsync("x", cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.DoesNotContain(sink.All, r => r.Cost > 0);
    }

    /// <summary>When a stream has already started, preserve usage reported before the failure.</summary>
    [Fact]
    public async Task An_error_after_the_start_of_a_Claude_stream_keeps_its_cost()
    {
        var recording = Fixture("anthropic-thinking-tool.sse").ReplaceLineEndings("\n");
        var start = recording[..(recording.IndexOf("\n\n", StringComparison.Ordinal) + 2)];
        Assert.Contains("message_start", start, StringComparison.Ordinal);
        await using var upstream = new FaultyProvider(FaultyReply.Body(
            start + "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n", "text/event-stream"));
        var sink = new Records();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = AnthropicProvider.Type, Endpoint = upstream.Url, ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct).ToChatResponseAsync(Ct));

        Assert.Contains(sink.All, r => r.Cost > 0);
    }

    private sealed class Records : ILlmUsageSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<LlmUsageRecord> All { get; } = new();

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            All.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_whole_Claude_message_instead_of_a_stream_is_a_regular_response()
    {
        await using var upstream = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-thinking-tool.json")));
        using var host = Host(AnthropicProvider.Type, upstream, "claude-haiku-5-5");
        var tool = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.",
            JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement);
        var streamed = await host.GetRequiredService<IZiarno>().Chat()
            .GetStreamingResponseAsync("x", new ChatOptions { Tools = [tool] }, Ct).ToChatResponseAsync(Ct);

        using var document = JsonDocument.Parse(Fixture("anthropic-thinking-tool.json"));
        var whole = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5");
        Assert.Equal(whole.Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.CallId), streamed.Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.CallId));
        Assert.Equal(whole.Text, streamed.Text);
        Assert.Equal(whole.Usage!.OutputTokenCount, streamed.Usage!.OutputTokenCount);
        Assert.Equal(whole.FinishReason, streamed.FinishReason);
    }

    [Theory]
    [InlineData("max_tokens", "length")]
    [InlineData("model_length", "length")]
    [InlineData("sensitive", "content_filter")]
    [InlineData("eos", "stop")]
    [InlineData("a_new_reason", "a_new_reason")]
    public async Task Finish_reasons_of_other_servers_are_not_all_a_complete_answer(string reason, string expected)
    {
        var body = System.Text.RegularExpressions.Regex.Replace(Fixture(Path.Combine("chat-completions", "openrouter-haiku-text.json")),
            "\"finish_reason\":\\s*\"stop\"", $"\"finish_reason\":\"{reason}\"");
        Assert.Contains($"\"{reason}\"", body, StringComparison.Ordinal);
        await using var upstream = new FaultyProvider(FaultyReply.Body(body));
        var response = await AskAsync(upstream, OpenAICompatibleProvider.Type, "m", streaming: false);
        Assert.Equal(expected, response.FinishReason?.Value);
    }

    [Theory]
    [InlineData("insufficient_system_resource")]
    [InlineData("network_error")]
    [InlineData("abort")]
    public async Task An_interrupted_generation_is_an_error_and_not_a_short_answer(string reason)
    {
        var body = System.Text.RegularExpressions.Regex.Replace(Fixture(Path.Combine("chat-completions", "openrouter-haiku-text.json")),
            "\"finish_reason\":\\s*\"stop\"", $"\"finish_reason\":\"{reason}\"");
        await using var upstream = new FaultyProvider(FaultyReply.Body(body));
        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(upstream, OpenAICompatibleProvider.Type, "m", streaming: false));
        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UNEXPECTED_TOOL_CALL")]
    [InlineData("TOO_MANY_TOOL_CALLS")]
    [InlineData("MISSING_THOUGHT_SIGNATURE")]
    public void Gemini_generation_stopped_at_a_tool_call_is_an_error(string reason)
    {
        using var document = JsonDocument.Parse(Changed("gemini-function-call.json", "\"STOP\"", $"\"{reason}\""));
        var error = Assert.Throws<LlmException>(() => GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.8-flash"));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AnthropicProvider.Type, false)]
    [InlineData(AnthropicProvider.Type, true)]
    [InlineData(OpenAIProvider.OpenAIType, false)]
    [InlineData(OpenAIProvider.OpenAIType, true)]
    public async Task A_200_body_that_is_no_answer_is_an_error(string type, bool streaming)
    {
        await using var upstream = new FaultyProvider(FaultyReply.Body("""{"status":"ok"}"""));
        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(upstream, type, "test-model", streaming));
        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Reasoning_content_goes_back_with_the_calls_of_the_same_server(bool streaming)
    {
        // DeepSeek refuses the round after a tool call without the reasoning_content of that turn.
        var fixture = Path.Combine("chat-completions", streaming ? "openrouter-haiku-thinking-tool.sse" : "openrouter-haiku-thinking-tool.json");
        var body = System.Text.RegularExpressions.Regex.Replace(Fixture(fixture), "\"reasoning\":\\s*(\"(?:[^\"\\\\]|\\\\.)*\")", "\"reasoning_content\":$1")
            .Replace("\"reasoning_details\"", "\"other_details\"", StringComparison.Ordinal);
        await using var upstream = new FaultyProvider(streaming ? FaultyReply.Stream(body) : FaultyReply.Body(body));
        using var host = Host(OpenAICompatibleProvider.Type, upstream, "deepseek-v4");
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var tool = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement);
        var options = new ChatOptions { Tools = [tool] };
        var response = streaming ? await chat.GetStreamingResponseAsync("x", options, Ct).ToChatResponseAsync(Ct) : await chat.GetResponseAsync("x", options, Ct);

        var reasoning = string.Concat(response.Messages[0].Contents.OfType<TextReasoningContent>().Select(r => r.Text));
        Assert.NotEmpty(reasoning);
        var saved = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(response.Messages[0], AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        var call = Assert.Single(saved.Contents.OfType<FunctionCallContent>());
        ChatMessage[] history = [new(ChatRole.User, "x"), saved, new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "ok")])];

        Assert.Equal(reasoning, Assistant(history, "deepseek-v4")!["reasoning_content"]?.GetValue<string>());
        Assert.Null(Assistant(history, "another-model")!["reasoning_content"]);

        static JsonNode? Assistant(ChatMessage[] history, string model) => ((JsonArray)ChatCompletionsRequest.Build(
                history, new ChatOptions { ModelId = model }, Compatible, stream: false)["messages"]!)
            .Single(m => m!["role"]!.GetValue<string>() == "assistant");
    }

    [Theory]
    [InlineData("Podaj trzy miasta.", true)]
    [InlineData("Podaj trzy miasta jako JSON.", false)]
    public void JSON_mode_of_the_Responses_API_always_mentions_JSON(string prompt, bool added)
    {
        var body = ResponsesRequest.Build([new(ChatRole.User, prompt)], new ChatOptions { ModelId = "gpt-6-luna", Instructions = "Odpowiadaj jako JSON.", ResponseFormat = ChatResponseFormat.Json },
            ResponsesRequestTests.Settings, stream: false);
        var input = (JsonArray)body["input"]!;
        Assert.Equal(added ? 2 : 1, input.Count);
        Assert.Contains("JSON", input[^1]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        if (added)
        {
            Assert.Equal("developer", input[1]!["role"]!.GetValue<string>());
        }
    }

    [Fact]
    public void A_recorded_Claude_turn_does_not_end_with_thinking()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-thinking-tool.json"));
        var segment = AnthropicSegment.FromJson(document.RootElement);
        segment.StopReason = "max_tokens";
        segment.Blocks.RemoveAll(b => b["type"]!.GetValue<string>() is not "thinking");
        Assert.NotEmpty(segment.Blocks);
        segment.Blocks.Insert(0, new JsonObject { ["type"] = "text", ["text"] = "Zaczynam." });
        var response = AnthropicChatClient.BuildResponse([segment], "anthropic", "claude-haiku-5-5");

        var body = AnthropicRequest.Build([new(ChatRole.User, "x"), response.Messages[0], new(ChatRole.User, "dalej")],
            new ChatOptions { ModelId = "claude-haiku-5-5" }, Claude, stream: false, useFallback: false);

        var turn = Assert.Single(((JsonArray)body["messages"]!).OfType<JsonObject>(), m => m["role"]!.GetValue<string>() == "assistant");
        Assert.Equal("text", Assert.Single((JsonArray)turn["content"]!)!["type"]!.GetValue<string>());
    }

    [Fact]
    public void An_unfinished_search_stays_only_at_the_end_of_the_conversation()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-pause-web-search.json"));
        var segment = AnthropicSegment.FromJson(document.RootElement);
        var results = segment.Blocks.Where(b => b["type"]!.GetValue<string>() == "web_search_tool_result").Select(b => b["tool_use_id"]!.GetValue<string>()).ToHashSet();
        var last = segment.Blocks.FindLastIndex(b => b["type"]!.GetValue<string>() == "web_search_tool_result");
        if (segment.Blocks.TrueForAll(b => b["type"]!.GetValue<string>() != "server_tool_use" || results.Contains(b["id"]!.GetValue<string>())))
        {
            segment.Blocks.RemoveAt(last);   // the recording as it looks when the pause comes before the result
        }

        var paused = AnthropicChatClient.BuildResponse([segment], "anthropic", "claude-haiku-5-5").Messages[0];
        var options = new ChatOptions { ModelId = "claude-haiku-5-5" };
        Assert.True(Unanswered(AnthropicRequest.Build([new(ChatRole.User, "x"), paused], options, Claude, stream: false, useFallback: false)));
        Assert.False(Unanswered(AnthropicRequest.Build([new(ChatRole.User, "x"), paused, new(ChatRole.User, "dalej")], options, Claude, stream: false, useFallback: false)));

        static bool Unanswered(JsonObject body)
        {
            var blocks = ((JsonArray)body["messages"]!).SelectMany(m => m!["content"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var answered = blocks.Select(b => b["tool_use_id"]?.GetValue<string>()).ToHashSet();
            return blocks.Exists(b => b["type"]!.GetValue<string>() == "server_tool_use" && !answered.Contains(b["id"]!.GetValue<string>()));
        }
    }

    /// <summary>
    /// Recorded in December 2026 from claude-sonnet-5-6, which called the web search and a tool of the application in one step. The search runs after
    /// the result of the tool arrives, so its result stands in the next answer.
    /// </summary>
    [Fact]
    public void A_search_that_waits_for_a_tool_of_the_application_goes_back_with_the_result_of_the_tool()
    {
        var (history, options) = SearchThatWaited();
        var waiting = history[..3];
        Assert.Equal(["server_tool_use", "tool_use", "tool_result"], Types(waiting, options));

        // Any other text closes the turn, and a request without the search tool cannot run the search.
        Assert.Equal(["tool_use", "tool_result", "text"], Types([.. waiting, new(ChatRole.User, "Hurry up.")], options));
        Assert.Equal(["tool_use", "tool_result"], Types(waiting, new ChatOptions { ModelId = options.ModelId }));

        // Tools of the raw request count instead; a factory that changes something else does not offer a search.
        Assert.Equal(["tool_use", "tool_result"], Types(waiting, Raw(new JsonObject { ["top_k"] = 5 })));
        Assert.Equal(["tool_use", "tool_result"], Types(waiting, Raw(new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "read_stock" }) })));
        Assert.Equal(["server_tool_use", "tool_use", "tool_result"],
            Types(waiting, Raw(new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["type"] = "web_search_20260209", ["name"] = "web_search" }) })));

        ChatOptions Raw(JsonObject body) => new() { ModelId = options.ModelId, RawRepresentationFactory = _ => body.DeepClone() };
    }

    /// <summary>The last answer had only the result of a search that is missing, so nothing is left of it.</summary>
    [Fact]
    public void Conversation_that_ends_with_the_result_of_a_missing_search_is_still_sent()
    {
        var (history, options) = SearchThatWaited();
        history[1].AdditionalProperties = null;
        using var document = JsonDocument.Parse(Fixture("anthropic-search-waits-for-tool-02.json"));
        var segment = AnthropicSegment.FromJson(document.RootElement);
        segment.Blocks.RemoveRange(3, segment.Blocks.Count - 3);
        history[3] = AnthropicChatClient.BuildResponse([segment], "anthropic", "claude-sonnet-5-6").Messages[0];

        Assert.Equal(["tool_use", "tool_result"], Types(history, options));
    }

    [Fact]
    public void A_search_and_its_result_in_the_next_answer_stay_in_the_conversation()
    {
        var (history, options) = SearchThatWaited();
        string[] recorded = [.. Recorded("anthropic-search-waits-for-tool.json"), "tool_result", .. Recorded("anthropic-search-waits-for-tool-02.json"), "text"];
        Assert.Contains("code_execution_tool_result", recorded);

        Assert.Equal(recorded, Types([.. history, new(ChatRole.User, "Thanks.")], options));
        Assert.Equal(recorded, Types([.. history, new(ChatRole.User, "Thanks.")], new ChatOptions { ModelId = options.ModelId }));
    }

    /// <summary>Claude answered with a 400 ("source tool … not found") when a search stayed without the code that had run it.</summary>
    [Fact]
    public void Nothing_is_left_of_a_search_whose_message_was_changed_by_the_application()
    {
        var (history, options) = SearchThatWaited();
        history[1].AdditionalProperties = null;

        var blocks = Blocks([.. history, new(ChatRole.User, "Thanks.")], options);

        var ids = blocks.Select(b => (string?)b["id"]).OfType<string>().ToHashSet();
        Assert.All(blocks.Select(b => (string?)b["tool_use_id"] ?? (string?)b["caller"]?["tool_id"]).OfType<string>(), id => Assert.Contains(id, ids));
        Assert.Equal(["tool_use", "tool_result", "thinking", "server_tool_use"], blocks.Take(4).Select(b => (string)b["type"]!));   // the later searches stay
        Assert.Equal(2, blocks.Count(b => (string?)b["type"] == "web_search_tool_result"));
    }

    [Fact]
    public void Nothing_is_left_of_a_search_run_by_code_that_was_paused_before_its_end()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-search-waits-for-tool-02.json"));
        var segment = AnthropicSegment.FromJson(document.RootElement);
        segment.Blocks.RemoveRange(0, 4);   // starts with the second code of the recording, which is complete
        segment.Blocks.RemoveRange(segment.Blocks.FindLastIndex(b => (string?)b["type"] == "code_execution_tool_result"), 4);
        var paused = AnthropicChatClient.BuildResponse([segment], "anthropic", "claude-sonnet-5-6").Messages[0];
        var options = new ChatOptions { ModelId = "claude-sonnet-5-6", Tools = [new HostedWebSearchTool()] };
        string[] complete = ["server_tool_use", "server_tool_use", "web_search_tool_result", "code_execution_tool_result"];

        Assert.Equal([.. complete, "thinking", .. complete[..3]], Types([new(ChatRole.User, "x"), paused], options));   // Claude goes on with it
        Assert.Equal([.. complete, "text"], Types([new(ChatRole.User, "x"), paused, new(ChatRole.User, "And now?")], options));
    }

    private static (List<ChatMessage> History, ChatOptions Options) SearchThatWaited()
    {
        var first = Answer("anthropic-search-waits-for-tool.json");
        var call = Assert.Single(first.Contents.OfType<FunctionCallContent>());
        return ([new(ChatRole.User, "PostgreSQL version and our stock?"), first, new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "17 pieces")]),
            Answer("anthropic-search-waits-for-tool-02.json")], new ChatOptions { ModelId = "claude-sonnet-5-6", Tools = [new HostedWebSearchTool()] });

        static ChatMessage Answer(string fixture)
        {
            using var document = JsonDocument.Parse(Fixture(fixture));
            return AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-sonnet-5-6").Messages[0];
        }
    }

    private static List<JsonObject> Blocks(List<ChatMessage> history, ChatOptions options) =>
        [.. ((JsonArray)AnthropicRequest.Build(history, options, Claude, stream: false, useFallback: false, client: NoClient.Instance)["messages"]!)
            .Skip(1).SelectMany(m => (JsonArray)m!["content"]!).OfType<JsonObject>()];

    /// <summary>Only an argument for RawRepresentationFactory; it does not call a model.</summary>
    private sealed class NoClient : IChatClient
    {
        public static readonly NoClient Instance = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static IEnumerable<string> Types(List<ChatMessage> history, ChatOptions options) => Blocks(history, options).Select(b => (string)b["type"]!);

    private static IEnumerable<string> Recorded(string fixture) => JsonNode.Parse(Fixture(fixture))!["content"]!.AsArray().Select(b => (string)b!["type"]!);

    /// <summary>The newer web search runs in code: the search names the code as its caller, so the result of the code has to come back as well.</summary>
    [Fact]
    public void Result_of_code_that_ran_a_search_goes_back_to_Claude()
    {
        using var document = JsonDocument.Parse(Fixture("anthropic-pause-web-search.json"));
        var segment = AnthropicSegment.FromJson(document.RootElement);
        segment.Blocks.Insert(0, new JsonObject { ["type"] = "server_tool_use", ["id"] = "srvtoolu_code", ["name"] = "code_execution", ["input"] = new JsonObject() });
        segment.Blocks.Add(new JsonObject { ["type"] = "code_execution_tool_result", ["tool_use_id"] = "srvtoolu_code", ["content"] = new JsonObject() });

        var answer = AnthropicChatClient.BuildResponse([segment], "anthropic", "claude-sonnet-5-6").Messages[0];
        var body = AnthropicRequest.Build([new(ChatRole.User, "x"), answer, new(ChatRole.User, "dalej")], new ChatOptions { ModelId = "claude-sonnet-5-6" }, Claude, stream: false, useFallback: false);

        var blocks = ((JsonArray)body["messages"]!).SelectMany(m => m!["content"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        Assert.Contains(blocks, b => (string?)b["id"] == "srvtoolu_code");
        Assert.Contains(blocks, b => (string?)b["type"] == "code_execution_tool_result" && (string?)b["tool_use_id"] == "srvtoolu_code");
    }

    [Fact]
    public void Blank_text_in_a_tool_result_is_left_out_for_Claude()
    {
        var body = AnthropicRequest.Build(
        [
            new(ChatRole.User, "x"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "zrzut", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new List<AIContent> { new TextContent(" "), new DataContent(new byte[] { 1 }, "image/png") })]),
        ], new ChatOptions { ModelId = "claude-haiku-5-5" }, Claude, stream: false, useFallback: false);

        var result = ((JsonArray)((JsonArray)body["messages"]!)[^1]!["content"]!)[0]!;
        Assert.Equal("image", Assert.Single((JsonArray)result["content"]!)!["type"]!.GetValue<string>());
    }
}

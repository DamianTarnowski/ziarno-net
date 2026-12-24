using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The <c>chat/completions</c> parser on recordings of real calls from November 2026 (<c>Fixtures/chat-completions</c>):
/// OpenRouter (Claude Haiku 5.5, Gemini 3.1 Flash Lite, gpt-oss-20b) and Ollama <c>/v1</c> (gemma4:26b). Responses go through
/// a local <see cref="FaultyProvider"/> and the whole Ziarno pipeline (cost, records, tool loop); transport faults (a cut stream,
/// an error in a 200 response and in the middle of a stream) check the error paths without a model.
/// </summary>
public sealed class ChatCompletionsParserTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat-completions", name);

    private static string Text(string name) => File.ReadAllText(Fixture(name));

    private static ServiceProvider Host(FaultyProvider upstream, string model, bool providerCost = true, FaultyProvider? spare = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["or"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = upstream.Url + "api/v1", ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["m"] = new()
            {
                Provider = "or", Model = model,
                Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 2m, UseProviderCost = providerCost },
            };
            o.Tasks["default"] = new() { Model = "m" };
            if (spare is not null)
            {
                o.Providers["zapas"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = spare.Url + "v1", TimeoutSeconds = 10, Settings = { ["RequireApiKey"] = "false" } };
                o.Models["zapas"] = new() { Provider = "zapas", Model = "gemma4:26b", Local = true };
                o.Tasks["z-zapasem"] = new() { Model = "m", Fallback = ["zapas"] };
            }
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("a", "b", 2)]
    [InlineData("a", "a", 1)]
    [InlineData("a", null, 1)]
    [InlineData(null, null, 1)]
    public void Reasoning_blocks_without_index_and_with_different_ids_stay_separate(string? first, string? second, int expected)
    {
        var state = new ChatCompletionsStreamState("or", "test-model");
        foreach (var (id, data) in new[] { (first, "AAA"), (second, "BBB") })
        {
            state.Apply("""{"choices":[{"index":0,"delta":{"reasoning_details":[{"type":"reasoning.encrypted",ID"data":"DATA"}]}}]}"""
                .Replace("ID", id is null ? "" : $"\"id\":\"{id}\",", StringComparison.Ordinal).Replace("DATA", data, StringComparison.Ordinal));
        }

        state.Apply("""{"choices":[{"index":0,"delta":{"content":"x"},"finish_reason":"stop"}]}""");

        using var details = JsonDocument.Parse((string)Assert.Single(state.Complete()).AdditionalProperties![ChatCompletionsRequest.ReasoningDetailsKey]!);
        Assert.Equal(expected == 2 ? ["AAA", "BBB"] : ["AAABBB"], details.RootElement.EnumerateArray().Select(b => b.GetProperty("data").GetString()));
    }

    /// <summary>A counter reported later wins, also when it is zero; one that is missing there keeps its earlier value.</summary>
    [Theory]
    [InlineData("\"cache_write_tokens\":0,", 0, 0)]
    [InlineData("\"cache_write_tokens\":30,", 30, 30)]
    [InlineData("\"cache_write_tokens\":30,\"cache_creation_token_details\":{\"ephemeral_1h_input_tokens\":0},", 30, 0)]
    [InlineData("", 80, 60)]
    public void Cache_writes_of_a_stream_are_those_reported_last(string last, long expected, long expectedHour)
    {
        var state = new ChatCompletionsStreamState("or", "test-model", readCacheExpiry: true);
        foreach (var written in new[] { "\"cache_write_tokens\":80,\"cache_creation_token_details\":{\"ephemeral_1h_input_tokens\":60},", last })
        {
            state.Apply("""{"choices":[],"usage":{"prompt_tokens":100,"completion_tokens":2,"prompt_tokens_details":{WRITTEN"cached_tokens":0}}}"""
                .Replace("WRITTEN", written, StringComparison.Ordinal));
        }

        state.Apply("""{"choices":[{"index":0,"delta":{"content":"x"},"finish_reason":"stop"}]}""");

        var usage = Assert.Single(state.Complete().SelectMany(u => u.Contents).OfType<UsageContent>()).Details;
        Assert.Equal((expected, expectedHour), (ModelPricing.CacheWriteTokens(usage), ModelPricing.CacheWrite1hTokens(usage)));
    }

    private static async Task<ChatResponse> StreamAsync(IChatClient chat, string prompt, ChatOptions? options = null)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync(prompt, options, Ct))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    [Fact]
    public async Task OpenRouter_text_usage_and_cost_from_usage()
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture("openrouter-haiku-text.json")));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");

        var response = await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Stolica Polski?", cancellationToken: Ct);

        Assert.Equal("Warszawa", response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(33, response.Usage!.InputTokenCount);
        Assert.Equal(7, response.Usage.OutputTokenCount);
        Assert.Equal(0, response.Usage.CachedInputTokenCount);
        Assert.Equal(6_800, response.Usage.AdditionalCounts![ZiarnoKeys.ProviderCostNanos]);
        Assert.Equal(0.0000068m, response.GetCost());   // from usage.cost, not from the 1 / 2 USD rates (0.000047)
    }

    [Fact]
    public async Task Without_UseProviderCost_the_cost_comes_from_the_pricing_rates()
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture("openrouter-haiku-text.json")));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5", providerCost: false);

        var response = await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Stolica Polski?", cancellationToken: Ct);

        Assert.Equal(((33 * 1m) + (7 * 2m)) / 1_000_000m, response.GetCost());
    }

    [Fact]
    public void Gemini_tool_call_with_encrypted_reasoning_to_replay()
    {
        using var document = JsonDocument.Parse(Text("openrouter-gemini-tool-call.json"));
        var response = ChatCompletionsParser.Parse(document.RootElement, "or", "google/gemini-3.1-flash-lite");

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal("pobierz_kurs", call.Name);
        Assert.Equal("EUR", call.Arguments!["waluta"]!.ToString());
        Assert.Null(call.Exception);
        Assert.Equal(110, response.Usage!.ReasoningTokenCount);

        var properties = response.Messages[0].AdditionalProperties!;
        var details = JsonDocument.Parse((string)properties[ChatCompletionsRequest.ReasoningDetailsKey]!).RootElement;
        Assert.Equal("reasoning.encrypted", details[0].GetProperty("type").GetString());
        Assert.Equal(call.CallId, details[0].GetProperty("id").GetString());

        // The next round to the same provider and model gets reasoning_details verbatim.
        var body = ChatCompletionsRequest.Build(
            [new ChatMessage(ChatRole.User, "x"), response.Messages[0], new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "4.2735")])],
            new ChatOptions { ModelId = "google/gemini-3.1-flash-lite" },
            ChatCompletionsSettings.From(new Providers.ProviderContext("or", new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "https://openrouter.ai/api/v1" }, new ServiceCollection().BuildServiceProvider())),
            stream: false);
        Assert.Equal(details[0].GetProperty("data").GetString(), body["messages"]![1]!["reasoning_details"]![0]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gemini_stream_assembles_the_tool_and_reasoning_details_from_fragments()
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture("openrouter-gemini-tool-call.sse")));
        using var host = Host(upstream, "google/gemini-3.1-flash-lite");
        var declaration = AIFunctionFactory.CreateDeclaration("pobierz_kurs", "Kurs.", JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"}}}""").RootElement);

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Kurs EUR?", new ChatOptions { Tools = [declaration] });

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        var message = Assert.Single(response.Messages);
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal("call_9381312825853412667", call.CallId);
        Assert.Equal("EUR", call.Arguments!["waluta"]!.ToString());
        var details = JsonDocument.Parse((string)message.AdditionalProperties![ChatCompletionsRequest.ReasoningDetailsKey]!).RootElement;
        Assert.Equal(1, details.GetArrayLength());
        Assert.Equal("google-gemini-v1", details[0].GetProperty("format").GetString());
        Assert.StartsWith("AY89a1/acTKX", details[0].GetProperty("data").GetString(), StringComparison.Ordinal);
        Assert.True(response.Usage!.InputTokenCount > 0);
        Assert.NotNull(response.GetCost());
    }

    [Fact]
    public async Task Gpt_oss_stream_reasoning_as_text_and_cached_tokens()
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture("openrouter-oss-reasoning.sse")));
        using var host = Host(upstream, "openai/gpt-oss-20b");

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "17 × 23?");

        Assert.Equal("391", response.Text);
        var reasoning = string.Concat(response.Messages[0].Contents.OfType<TextReasoningContent>().Select(r => r.Text));
        Assert.Equal("Compute 17*23=391.", reasoning);   // only from the reasoning field, without duplicate text from reasoning_details
        Assert.Equal(84, response.Usage!.InputTokenCount);
        Assert.Equal(64, response.Usage.CachedInputTokenCount);
        Assert.Equal(8, response.Usage.ReasoningTokenCount);
        Assert.Equal(0.00000473m, response.GetCost());
    }

    [Fact]
    public void Claude_reasoning_as_text_and_signature_before_the_tool()
    {
        using var document = JsonDocument.Parse(Text("openrouter-haiku-thinking-tool.json"));
        var response = ChatCompletionsParser.Parse(document.RootElement, "or", "anthropic/claude-haiku-5.5");

        var contents = response.Messages[0].Contents;
        Assert.IsType<TextReasoningContent>(contents[0]);
        Assert.StartsWith("I'm converting", ((TextReasoningContent)contents[0]).Text, StringComparison.Ordinal);
        Assert.Equal("pomnoz", Assert.Single(contents.OfType<FunctionCallContent>()).Name);
        var details = JsonDocument.Parse((string)response.Messages[0].AdditionalProperties![ChatCompletionsRequest.ReasoningDetailsKey]!).RootElement;
        Assert.False(string.IsNullOrEmpty(details[0].GetProperty("signature").GetString()));
    }

    [Fact]
    public async Task Claude_stream_reasoning_details_joined_into_one_block_with_a_signature()
    {
        var recorded = Text("openrouter-haiku-thinking-tool.sse");
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture("openrouter-haiku-thinking-tool.sse")));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");
        var declaration = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.",
            JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""").RootElement);

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Zagadka", new ChatOptions { Tools = [declaration] });

        // The full reasoning text from the recording (reasoning fields) appears once, although the same pieces are also in reasoning_details.
        var expected = new System.Text.StringBuilder();
        foreach (var line in recorded.Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal)))
        {
            using var chunk = JsonDocument.Parse(line[6..]);
            foreach (var choice in chunk.RootElement.GetProperty("choices").EnumerateArray())
            {
                if (choice.GetProperty("delta").TryGetProperty("reasoning", out var piece) && piece.ValueKind == JsonValueKind.String)
                {
                    expected.Append(piece.GetString());
                }
            }
        }

        var message = Assert.Single(response.Messages);
        Assert.Equal(expected.ToString(), string.Concat(message.Contents.OfType<TextReasoningContent>().Select(r => r.Text)));
        Assert.Equal("B", Assert.Single(message.Contents.OfType<FunctionCallContent>()).Arguments!["litera"]!.ToString());
        var details = JsonDocument.Parse((string)message.AdditionalProperties![ChatCompletionsRequest.ReasoningDetailsKey]!).RootElement;
        var block = Assert.Single(details.EnumerateArray());
        Assert.Equal(expected.ToString(), block.GetProperty("text").GetString());
        Assert.StartsWith("CAQS", block.GetProperty("signature").GetString(), StringComparison.Ordinal);
        Assert.Equal("anthropic-claude-v1", block.GetProperty("format").GetString());
    }

    [Theory]
    [InlineData("openrouter-haiku-truncated-tool.json")]   // without streaming, OpenRouter returns a call with arguments "{}", which do parse!
    [InlineData("openrouter-haiku-truncated-tool.sse")]
    public async Task Tool_call_truncated_by_the_limit_is_OutputTruncated_and_not_empty_arguments(string fixture)
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture(fixture)));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");
        var executed = 0;
        var tool = AIFunctionFactory.Create((string tresc) => { executed++; return "ok"; }, "zapisz_notatke");
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var options = new ChatOptions { Tools = [tool], MaxOutputTokens = 40 };

        var error = await Assert.ThrowsAsync<LlmException>(() => fixture.EndsWith(".sse", StringComparison.Ordinal)
            ? StreamAsync(chat, "Notatka", options)
            : chat.GetResponseAsync("Notatka", options, Ct));

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        Assert.Equal(0, executed);
    }

    [Fact]
    public async Task Ollama_v1_stream_usage_in_a_separate_chunk_after_finish_reason()
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture("ollama-v1-text.sse")));
        using var host = Host(upstream, "gemma4:26b");

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Stolica Polski?");

        Assert.Equal("Warszawa", response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(27, response.Usage!.InputTokenCount);
        Assert.Equal(3, response.Usage.OutputTokenCount);
        Assert.Single(response.Messages);
    }

    [Fact]
    public void Text_truncated_by_the_limit_is_a_regular_response_with_Length()
    {
        using var document = JsonDocument.Parse(Text("openrouter-haiku-truncated-text.json"));
        var response = ChatCompletionsParser.Parse(document.RootElement, "or", "anthropic/claude-haiku-5.5");
        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.False(string.IsNullOrEmpty(response.Text));
    }

    [Theory]
    [InlineData("ollama-v1-tool-call.json")]
    [InlineData("ollama-v1-tool-call.sse")]
    public async Task Ollama_v1_tool_call_and_usage_without_cost(string fixture)
    {
        await using var upstream = new FaultyProvider(FaultyReply.FromFile(Fixture(fixture)));
        using var host = Host(upstream, "gemma4:26b");
        var declaration = AIFunctionFactory.CreateDeclaration("pobierz_kurs", "Kurs.", JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"}}}""").RootElement);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var options = new ChatOptions { Tools = [declaration] };

        var response = fixture.EndsWith(".sse", StringComparison.Ordinal) ? await StreamAsync(chat, "Kurs EUR?", options) : await chat.GetResponseAsync("Kurs EUR?", options, Ct);

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal("EUR", Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>()).Arguments!["waluta"]!.ToString());
        Assert.Equal(277, response.Usage!.InputTokenCount);
        Assert.Null(response.Messages[0].AdditionalProperties?.GetValueOrDefault(ChatCompletionsRequest.ReasoningDetailsKey));
        Assert.Equal(277m / 1_000_000m + (18 * 2m / 1_000_000m), response.GetCost());   // no usage.cost: the rates apply despite UseProviderCost
    }

    [Fact]
    public async Task Stream_without_the_index_field_assembles_one_call_and_one_reasoning_block()
    {
        // A Claude recording with the index field removed from tool fragments and reasoning_details, as servers without index return them.
        var recorded = Text("openrouter-haiku-thinking-tool.sse")
            .Replace("\"index\":0,", "", StringComparison.Ordinal)
            .Replace(",\"index\":0}", "}", StringComparison.Ordinal);
        Assert.DoesNotContain("\"index\":", recorded, StringComparison.Ordinal);
        await using var upstream = new FaultyProvider(FaultyReply.Stream(recorded));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");
        var declaration = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.",
            JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""").RootElement);

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Zagadka", new ChatOptions { Tools = [declaration] });

        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.Equal("B", call.Arguments!["litera"]!.ToString());
        var details = JsonDocument.Parse((string)response.Messages[0].AdditionalProperties![ChatCompletionsRequest.ReasoningDetailsKey]!).RootElement;
        Assert.Equal(1, details.GetArrayLength());
        Assert.StartsWith("CAQS", details[0].GetProperty("signature").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stream_request_answered_with_JSON_instead_of_SSE_carries_the_provider_error()
    {
        // A stream request, and the gateway answers 200 with an error JSON (shape from the OpenRouter documentation): 402, not "no finish_reason".
        await using var upstream = FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast,
            FaultyReply.Body("""{"error":{"code":402,"message":"Insufficient credits"}}"""),
            FaultyReply.FromFile(Fixture("openrouter-haiku-text.json")));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var error = await Assert.ThrowsAsync<LlmException>(() => StreamAsync(chat, "x"));
        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);

        // A whole JSON response instead of a stream: a regular response delivered as updates.
        var response = await StreamAsync(chat, "Stolica Polski?");
        Assert.Equal("Warszawa", response.Text);
        Assert.Equal(0.0000068m, response.GetCost());
    }

    [Fact]
    public void Tool_call_interrupted_by_the_content_filter_is_not_executed()
    {
        // A Gemini recording with a different finish reason: the content filter interrupted a turn with a call.
        var json = Text("openrouter-gemini-tool-call.json").Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":\"content_filter\"", StringComparison.Ordinal);
        Assert.Contains("content_filter", json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);

        var error = Assert.Throws<LlmException>(() => ChatCompletionsParser.Parse(document.RootElement, "or", "google/gemini-3.1-flash-lite"));
        Assert.Equal(LlmErrorKind.ContentFiltered, error.Kind);
    }

    [Theory]
    [InlineData("""{"type":"invalid_request_error","code":null,"message":"bad"}""", LlmErrorKind.InvalidRequest)]
    [InlineData("""{"type":"server_error","code":"rate_limit_exceeded","message":"slow"}""", LlmErrorKind.RateLimited)]
    [InlineData("""{"code":"credit_balance_exhausted","message":"no money"}""", LlmErrorKind.QuotaExhausted)]
    [InlineData("""{"code":429,"message":"Rate limit exceeded: upstream"}""", LlmErrorKind.RateLimited)]
    [InlineData("""{"code":400,"message":"This endpoint's maximum context length is 8192 tokens"}""", LlmErrorKind.ContextTooLong)]
    public void Error_object_with_text_code_type_and_numeric_code(string error, LlmErrorKind expected)
    {
        using var document = JsonDocument.Parse(error);
        Assert.Equal(expected, ChatCompletionsErrors.FromErrorObject(document.RootElement, "or", "m").Kind);
    }

    [Fact]
    public async Task HTTP_errors_for_a_nonexistent_model_and_insufficient_credits()
    {
        await using var upstream = FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast,
            FaultyReply.Status(400, Text("openrouter-error-invalid-model.json")),
            FaultyReply.Status(402, """{"error":{"code":402,"message":"Insufficient credits"}}"""));
        using var host = Host(upstream, "ziarno/nie-istnieje-0");
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var invalid = await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync("x", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.InvalidRequest, invalid.Kind);
        Assert.Equal(400, invalid.StatusCode);
        Assert.Equal("ziarno/nie-istnieje-0 is not a valid model ID", invalid.ProviderMessage);
        Assert.Equal("or", invalid.Provider);
        Assert.Equal("ziarno/nie-istnieje-0", invalid.ProviderModel);

        var credits = await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync("x", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.QuotaExhausted, credits.Kind);
    }

    [Fact]
    public async Task Provider_error_in_a_200_response_and_moderation()
    {
        // Shape from the OpenRouter documentation (openrouter.ai/docs/api-reference/errors): error without choices and status 200.
        await using var upstream = FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast,
            FaultyReply.Body("""{"error":{"code":502,"message":"Provider returned error","metadata":{"provider_name":"Google","raw":"upstream overloaded"}}}"""),
            FaultyReply.Status(403, """{"error":{"code":403,"message":"Input was flagged","metadata":{"reasons":["violence"],"flagged_input":"…","provider_name":"OpenAI","model_slug":"openai/gpt"}}}"""));
        using var host = Host(upstream, "google/gemini-3.1-flash-lite");
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var upstreamError = await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync("x", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.ServerError, upstreamError.Kind);
        Assert.Contains("Google", upstreamError.Message, StringComparison.Ordinal);
        Assert.Contains("upstream overloaded", upstreamError.Message, StringComparison.Ordinal);

        var flagged = await Assert.ThrowsAsync<LlmException>(() => chat.GetResponseAsync("x", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.ContentFiltered, flagged.Kind);
        Assert.Equal(["violence"], flagged.ProviderReasons);
    }

    [Fact]
    public async Task Mid_stream_error_and_a_cut_stream_go_to_the_fallback_model()
    {
        // A Gemini recording up to the first tool fragment, then an error event in the shape from the OpenRouter documentation.
        var recorded = Text("openrouter-gemini-tool-call.sse").Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var midStreamError = string.Join("\n\n", recorded.Take(2)) + "\n\n"
            + """data: {"id":"gen-x","object":"chat.completion.chunk","created":1794630000,"model":"google/gemini-3.1-flash-lite","error":{"code":502,"message":"Provider disconnected"},"choices":[{"index":0,"delta":{"content":""},"finish_reason":"error"}]}"""
            + "\n\n";
        await using var primary = FaultyProvider.Create(FaultyScriptExhaustion.RepeatLast,
            FaultyReply.Stream(midStreamError),
            FaultyReply.FromFile(Fixture("openrouter-gemini-tool-call.sse"), breakAfter: 2, then: StreamEnd.End));
        await using var spare = new FaultyProvider(FaultyReply.FromFile(Fixture("ollama-v1-text.json")));
        using var host = Host(primary, "google/gemini-3.1-flash-lite", spare: spare);
        var ai = host.GetRequiredService<IZiarno>();

        var error = await Assert.ThrowsAsync<LlmException>(() => StreamAsync(ai.Chat(), "x"));
        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Contains("Provider disconnected", error.Message, StringComparison.Ordinal);

        // A stream cut without finish_reason (regular end of connection) is Unavailable, and a task with a fallback answers from Ollama.
        var cut = await Assert.ThrowsAsync<LlmException>(() => StreamAsync(ai.Chat(), "x"));
        Assert.Equal(LlmErrorKind.Unavailable, cut.Kind);

        var rescued = await ai.Chat("z-zapasem").GetResponseAsync("Stolica?", cancellationToken: Ct);
        Assert.Equal("zapas", rescued.GetModelAlias());
    }

    [Fact]
    public async Task Parallel_calls_under_the_same_index_stay_separate()
    {
        static IEnumerable<string> Calls(ChatResponse response, string argument) =>
            response.Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.CallId + "=" + c.Arguments?[argument]);

        // Whole calls in one event, both with index 0, as Ollama /v1 used to send them (ollama/ollama#15457).
        var ollama = Text("ollama-v1-tool-call.sse").Replace("\r\n", "\n", StringComparison.Ordinal);
        var end = ollama.IndexOf("\n\n", StringComparison.Ordinal) + 2;
        var second = ollama[..end].Replace("call_wl2ccc1s", "call_second", StringComparison.Ordinal).Replace("EUR", "USD", StringComparison.Ordinal);
        await using var whole = new FaultyProvider(FaultyReply.Stream(ollama[..end] + second + ollama[end..]));
        using var wholeHost = Host(whole, "gemma4:26b");
        var rate = AIFunctionFactory.CreateDeclaration("pobierz_kurs", "Kurs.",
            JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"}}}""").RootElement);

        var response = await StreamAsync(wholeHost.GetRequiredService<IZiarno>().Chat(), "Kurs EUR i USD?", new ChatOptions { Tools = [rate] });

        Assert.Equal(["call_wl2ccc1s=EUR", "call_second=USD"], Calls(response, "waluta"));

        // A third call under the new number 1 and without an id is not appended to the second one, which was moved to that slot.
        var third = ollama[..end].Replace("\"index\":0,\"type\"", "\"index\":1,\"type\"", StringComparison.Ordinal)
            .Replace("\"id\":\"call_wl2ccc1s\",", "", StringComparison.Ordinal).Replace("EUR", "CHF", StringComparison.Ordinal);
        Assert.Contains("\"index\":1", third, StringComparison.Ordinal);
        Assert.DoesNotContain("call_wl2ccc1s", third, StringComparison.Ordinal);
        await using var mixed = new FaultyProvider(FaultyReply.Stream(ollama[..end] + second + third + ollama[end..]));
        using var mixedHost = Host(mixed, "gemma4:26b");
        var three = await StreamAsync(mixedHost.GetRequiredService<IZiarno>().Chat(), "Kurs?", new ChatOptions { Tools = [rate] });
        Assert.Equal(["EUR", "USD", "CHF"], three.Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.Arguments?["waluta"]?.ToString()));

        // Arguments in fragments without an id belong to the second call once it has been opened.
        var events = Text("openrouter-haiku-thinking-tool.sse").Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n").ToList();
        var calls = events.Where(e => e.Contains("\"tool_calls\":[", StringComparison.Ordinal)).ToList();
        events.InsertRange(events.IndexOf(calls[^1]) + 1, calls.Select(e => e
            .Replace("toolu_01EHHciz9tVpNNRdc928rgt2", "toolu_second", StringComparison.Ordinal)
            .Replace("\\\"B", "\\\"C", StringComparison.Ordinal)).ToList());
        await using var pieces = new FaultyProvider(FaultyReply.Stream(string.Join("\n\n", events)));
        using var piecesHost = Host(pieces, "anthropic/claude-haiku-5.5");
        var box = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.",
            JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""").RootElement);

        var split = await StreamAsync(piecesHost.GetRequiredService<IZiarno>().Chat(), "Zagadka", new ChatOptions { Tools = [box] });

        Assert.Equal(["toolu_01EHHciz9tVpNNRdc928rgt2=B", "toolu_second=C"], Calls(split, "litera"));
    }

    [Fact]
    public async Task Fragments_of_one_call_with_a_new_id_and_a_repeated_name_form_one_call()
    {
        // vLLM up to 0.8 with a named tool_choice: every fragment has the same index and name but a new random id; the last one may be empty.
        var ollama = Text("ollama-v1-tool-call.sse").Replace("\r\n", "\n", StringComparison.Ordinal);
        var end = ollama.IndexOf("\n\n", StringComparison.Ordinal) + 2;
        var opening = ollama[..end];
        const string arguments = """{\"waluta\":\"EUR\"}""";
        Assert.Contains(arguments, opening, StringComparison.Ordinal);
        string Piece(string id, string piece) => opening
            .Replace("call_wl2ccc1s", id, StringComparison.Ordinal)
            .Replace(arguments, piece, StringComparison.Ordinal);

        var stream = Piece("call_first", """{\"waluta\":""")
            + Piece("call_random2", """\"EU""")
            + Piece("call_random3", """R\"}""")
            + Piece("call_random4", "")
            + ollama[end..];
        await using var upstream = new FaultyProvider(FaultyReply.Stream(stream));
        using var host = Host(upstream, "gemma4:26b");
        var rate = AIFunctionFactory.CreateDeclaration("pobierz_kurs", "Kurs.",
            JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"}}}""").RootElement);

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Kurs EUR?", new ChatOptions { Tools = [rate] });

        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());
        Assert.Null(call.Exception);
        Assert.Equal("call_first", call.CallId);
        Assert.Equal("pobierz_kurs", call.Name);
        Assert.Equal("EUR", call.Arguments?["waluta"]?.ToString());
    }

    private static readonly AITool Box = AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.",
        JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""").RootElement);

    /// <summary>The recorded stream with its tool call fragments replaced by the result of <paramref name="rewrite"/>.</summary>
    private static async Task<ChatResponse> WithCallFragmentsAsync(string fixture, Func<List<string>, IEnumerable<string>> rewrite)
    {
        var events = Text(fixture).Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n").ToList();
        var calls = events.Where(e => e.Contains("\"tool_calls\":[", StringComparison.Ordinal)).ToList();
        var at = events.IndexOf(calls[0]);
        events.RemoveAll(calls.Contains);
        events.InsertRange(at, rewrite(calls));
        await using var upstream = new FaultyProvider(FaultyReply.Stream(string.Join("\n\n", events)));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");
        return await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Zagadka", new ChatOptions { Tools = [Box] });
    }

    [Fact]
    public async Task Fragments_go_to_the_call_under_their_index_also_when_the_calls_share_one_id()
    {
        const string id = "\"id\":\"toolu_01EHHciz9tVpNNRdc928rgt2\",";
        var response = await WithCallFragmentsAsync("openrouter-haiku-thinking-tool.sse", calls =>
        {
            // Two calls opened first, then their arguments; every fragment repeats the id that both calls have.
            var first = calls.Select(e => e.Contains(id, StringComparison.Ordinal) ? e : e.Replace("\"index\":0,\"function\"", "\"index\":0," + id + "\"function\"", StringComparison.Ordinal)).ToList();
            var second = first.Select(e => e.Replace("\"tool_calls\":[{\"index\":0", "\"tool_calls\":[{\"index\":1", StringComparison.Ordinal)
                .Replace("otworz_skrzynke", "zamknij_skrzynke", StringComparison.Ordinal).Replace("\\\"B", "\\\"C", StringComparison.Ordinal)).ToList();
            Assert.All(first.Concat(second), e => Assert.Contains(id, e, StringComparison.Ordinal));
            return [first[0], second[0], .. second.Skip(1), .. first.Skip(1)];
        });

        Assert.Equal(["otworz_skrzynke=B", "zamknij_skrzynke=C"],
            response.Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.Name + "=" + c.Arguments?["litera"]));
    }

    [Theory, InlineData("otworz_skrzynke"), InlineData("zamknij_skrzynke")]
    public async Task Calls_without_index_and_id_are_told_apart_by_the_name_after_complete_arguments(string second)
    {
        var response = await WithCallFragmentsAsync("openrouter-haiku-thinking-tool.sse", calls =>
        {
            var bare = calls.Select(e => e.Replace("\"index\":0,\"id\":\"toolu_01EHHciz9tVpNNRdc928rgt2\",", "", StringComparison.Ordinal)
                .Replace("\"tool_calls\":[{\"index\":0,", "\"tool_calls\":[{", StringComparison.Ordinal)).ToList();
            Assert.All(bare, e => Assert.DoesNotContain("\"tool_calls\":[{\"index\"", e, StringComparison.Ordinal));
            return [.. bare, .. bare.Select(e => e.Replace("otworz_skrzynke", second, StringComparison.Ordinal).Replace("\\\"B", "\\\"C", StringComparison.Ordinal))];
        });

        Assert.Equal(["otworz_skrzynke=B", second + "=C"],
            response.Messages[0].Contents.OfType<FunctionCallContent>().Select(c => c.Name + "=" + c.Arguments?["litera"]));
    }

    /// <summary>Recorded shapes joined in one stream: the text block and the encrypted block of Gemini both come with index 0.</summary>
    [Fact]
    public async Task Reasoning_blocks_of_different_types_under_one_index_stay_separate()
    {
        static string[] Events(string fixture) => Text(fixture).Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n");
        var text = Events("openrouter-oss-reasoning.sse").Where(e => e.Contains("\"reasoning_details\":[{", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, text.Count);
        var stream = string.Join("\n\n", [.. text, .. Events("openrouter-gemini-tool-call.sse")]);
        await using var upstream = new FaultyProvider(FaultyReply.Stream(stream));
        using var host = Host(upstream, "google/gemini-3.1-flash-lite");
        var rate = AIFunctionFactory.CreateDeclaration("pobierz_kurs", "Kurs.", JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"}}}""").RootElement);

        var response = await StreamAsync(host.GetRequiredService<IZiarno>().Chat(), "Kurs EUR?", new ChatOptions { Tools = [rate] });

        var details = JsonDocument.Parse((string)response.Messages[0].AdditionalProperties![ChatCompletionsRequest.ReasoningDetailsKey]!).RootElement;
        Assert.Equal(["reasoning.text", "reasoning.encrypted"], details.EnumerateArray().Select(d => d.GetProperty("type").GetString()));
        Assert.Equal("Compute 17*23=391.", details[0].GetProperty("text").GetString());
        Assert.False(details[0].TryGetProperty("data", out _));
        Assert.StartsWith("AY89a1/acTKX", details[1].GetProperty("data").GetString(), StringComparison.Ordinal);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Empty_reasoning_field_does_not_hide_the_reasoning_next_to_it(bool streaming)
    {
        var fixture = streaming ? "openrouter-haiku-thinking-tool.sse" : "openrouter-haiku-thinking-tool.json";
        var other = System.Text.RegularExpressions.Regex.Replace(Text(fixture), "\"reasoning\":\\s*(\"(?:[^\"\\\\]|\\\\.)*\")", "\"reasoning\":\"\",\"reasoning_content\":$1");
        Assert.Contains("\"reasoning_content\":\"", other, StringComparison.Ordinal);
        await using var upstream = new FaultyProvider(streaming ? FaultyReply.Stream(other) : FaultyReply.Body(other));
        using var host = Host(upstream, "anthropic/claude-haiku-5.5");
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var response = streaming ? await StreamAsync(chat, "17 × 23?") : await chat.GetResponseAsync("17 × 23?", cancellationToken: Ct);

        Assert.NotEmpty(string.Concat(response.Messages[0].Contents.OfType<TextReasoningContent>().Select(r => r.Text)));
    }
}

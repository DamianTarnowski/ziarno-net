using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Anthropic: building requests without a network and parsing responses recorded from claude-haiku-5-5 (November 3, 2026).</summary>
public sealed class AnthropicTests
{
    private const string Model = "claude-haiku-5-5";

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options = null, string model = Model)
    {
        options ??= new ChatOptions();
        options.ModelId ??= model;
        return AnthropicRequest.Build(messages, options, Settings, stream: false, useFallback: true);
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/png")]
    public void A_file_address_keeps_its_encoding(string mediaType)
    {
        const string address = "https://example.com/akta/Za%C5%82%C4%85cznik%201.pdf?sig=a%2Bb";
        var body = Build([new ChatMessage(ChatRole.User, [new UriContent(address, mediaType), new TextContent("Opisz.")])]);

        Assert.Equal(address, (string?)body["messages"]![0]!["content"]![0]!["source"]!["url"]);
    }

    [Fact]
    public void Approvals_in_history_are_skipped()
    {
        // History after an approval in Suggest mode: the approval request and response stay, next to the call and its result.
        var call = new FunctionCallContent("c1", "wystaw_fakture", new Dictionary<string, object?> { ["kwota"] = 1230 });
        List<ChatMessage> history =
        [
            new(ChatRole.User, "Wystaw fakturę na 1230 zł."),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("r1", call)]),
            new(ChatRole.User, [new ToolApprovalResponseContent("r1", true, call)]),
            new(ChatRole.Assistant, [call]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "Wystawiono FV/1/2026.")]),
            new(ChatRole.Assistant, "Wystawiłem fakturę FV/1/2026."),
            new(ChatRole.User, "Jakie faktury mamy teraz?"),
        ];

        var messages = Build(history)["messages"]!.AsArray();

        Assert.Equal(["user", "assistant", "user", "assistant", "user"], messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.DoesNotContain(messages, m => m!["content"] is JsonArray { Count: 0 });
    }

    private static ChatResponse ParseFixture(string name)
    {
        using var document = JsonDocument.Parse(Fixture(name));
        return AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", Model);
    }

    [Fact]
    public void Document_with_the_cache_flag_gets_an_explicit_marker()
    {
        var pdf = new DataContent("%PDF-1.7 treść"u8.ToArray(), "application/pdf")
        {
            AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true },
        };
        var plain = new DataContent("%PDF-1.7 inny"u8.ToArray(), "application/pdf");

        var blocks = Build([new ChatMessage(ChatRole.User, [pdf, plain, new TextContent("Przepisz strony 1–8.")])])["messages"]![0]!["content"]!.AsArray();

        Assert.Equal("ephemeral", blocks[0]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Null(blocks[1]!["cache_control"]);
        Assert.Equal("document", blocks[0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Response_with_thinking_and_a_tool_call()
    {
        var response = ParseFixture("anthropic-thinking-tool.json");

        var message = Assert.Single(response.Messages);
        Assert.Contains(message.Contents, c => c is TextReasoningContent { ProtectedData.Length: > 0 });
        Assert.Equal("otworz_skrzynke", Assert.Single(message.Contents.OfType<FunctionCallContent>()).Name);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.True(response.Usage!.CachedInputTokenCount > 0);
        Assert.True(response.Usage.InputTokenCount >= response.Usage.CachedInputTokenCount);
    }

    [Fact]
    public void Signed_thinking_blocks_return_unchanged_in_the_next_round()
    {
        var response = ParseFixture("anthropic-thinking-tool.json");
        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();

        var turns = Build(
        [
            new ChatMessage(ChatRole.User, "zagadka"),
            .. response.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "W skrzynce jest złoto.")]),
        ])["messages"]!.AsArray();

        var original = JsonNode.Parse(Fixture("anthropic-thinking-tool.json"))!["content"]!;
        Assert.True(JsonNode.DeepEquals(original, turns[1]!["content"]));
        var result = turns[2]!["content"]![0]!;
        Assert.Equal("tool_result", result["type"]!.GetValue<string>());
        Assert.Equal(call.CallId, result["tool_use_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stream_assembles_signed_thinking_and_a_tool_call()
    {
        string? messageId = null;
        AnthropicStreamState? state = null;
        state = new AnthropicStreamState("anthropic", Model, () => messageId ??= state!.Segment.Id ?? "x");
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Fixture("anthropic-thinking-tool.sse")));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "anthropic", Model, TestContext.Current.CancellationToken))
        {
            updates.AddRange(state.Apply(data));
        }

        Assert.True(state.Completed);
        var message = Assert.Single(updates.ToChatResponse().Messages);
        Assert.Contains(message.Contents, c => c is TextReasoningContent { ProtectedData.Length: > 0 });
        Assert.Single(message.Contents.OfType<FunctionCallContent>());
        var replay = AnthropicParser.ReplayBlocks(state.Segment.Blocks);
        Assert.Contains(replay, b => b?["type"]?.GetValue<string>() == "thinking" && b["signature"] is not null);
        Assert.Equal("tool_use", state.Segment.StopReason);
    }

    [Fact]
    public void Web_search_citations_and_server_results_stay_in_the_replay()
    {
        var response = ParseFixture("anthropic-web-search.json");

        Assert.Contains(response.Messages[0].Contents, c => c.Annotations?.OfType<CitationAnnotation>().Any(a => a.Url is not null) == true);
        var replay = JsonNode.Parse((string)response.Messages[0].AdditionalProperties![AnthropicRequest.ContentKey]!)!.AsArray();
        Assert.Contains(replay, b => b?["type"]?.GetValue<string>() == "web_search_tool_result");
        Assert.Contains(replay, b => b?["type"]?.GetValue<string>() == "server_tool_use");
        Assert.DoesNotContain(replay, b => b?["citations"] is not null);
    }

    [Fact]
    public void No_sampling_parameters_with_cache_and_no_forced_tool_where_the_API_forbids_it()
    {
        var tool = AIFunctionFactory.Create((string miasto) => "słonecznie", "pogoda", "Prognoza.");
        var options = new ChatOptions
        {
            Temperature = 0.2f,
            TopP = 0.9f,
            Instructions = "Krótko.",
            Tools = [tool],
            ToolMode = ChatToolMode.RequireSpecific("pogoda"),
            AllowMultipleToolCalls = false,
        };

        var opus = Build([new ChatMessage(ChatRole.User, "?")], options.Clone(), "claude-opus-5-5");
        var haiku = Build([new ChatMessage(ChatRole.User, "?")], options.Clone());

        Assert.Null(opus["temperature"]);
        Assert.Null(opus["top_p"]);
        Assert.Equal("auto", opus["tool_choice"]!["type"]!.GetValue<string>());
        Assert.True(opus["tool_choice"]!["disable_parallel_tool_use"]!.GetValue<bool>());
        Assert.Equal("tool", haiku["tool_choice"]!["type"]!.GetValue<string>());
        Assert.Equal("ephemeral", opus["system"]![0]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Equal("ephemeral", opus["cache_control"]!["type"]!.GetValue<string>());
        Assert.Equal("default", opus["fallbacks"]!.GetValue<string>());
        Assert.Null(haiku["fallbacks"]);
    }

    [Theory]
    [InlineData("claude-haiku-5-5", true)]
    [InlineData("claude-sonnet-5-5", false)]
    [InlineData("claude-opus-5-5", false)]
    public void Thinking_is_disabled_only_where_the_model_allows_it(string model, bool disabled)
    {
        var body = Build([new ChatMessage(ChatRole.User, "Streść.")], new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } }, model);

        Assert.Equal(disabled, body["thinking"]?["type"]?.GetValue<string>() == "disabled");
        Assert.Equal("low", body["output_config"]?["effort"]?.GetValue<string>());
    }

    [Fact]
    public void Strict_schema_without_unsupported_constraints_and_a_dictionary_as_an_instruction()
    {
        var strictTool = AIFunctionFactory.Create(
            ([System.ComponentModel.DataAnnotations.Range(1, 10)] int ilosc, int minimum) => ilosc, "zamow", "Zamawia.");
        var dictionaryFormat = ChatResponseFormat.ForJsonSchema(
            JsonDocument.Parse("""{"type":"object","additionalProperties":{"type":"integer"}}""").RootElement, "Ilosci");

        var body = Build([new ChatMessage(ChatRole.User, "?")], new ChatOptions { Tools = [strictTool], ResponseFormat = dictionaryFormat });

        var definition = body["tools"]![0]!;
        Assert.True(definition["strict"]!.GetValue<bool>());
        var schema = definition["input_schema"]!.ToJsonString();
        Assert.DoesNotContain("\"maximum\"", schema, StringComparison.Ordinal);
        Assert.NotNull(definition["input_schema"]!["properties"]!["minimum"]);
        Assert.Null(body["output_config"]?["format"]);
        Assert.Contains("JSON schema", body["system"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void History_from_another_provider_has_fixed_identifiers_and_results_at_the_start_of_the_turn()
    {
        var turns = Build(
        [
            new ChatMessage(ChatRole.User, "?"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call.1:x", "kurs", new Dictionary<string, object?> { ["waluta"] = "EUR" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call.1:x", "4.27")]),
            new ChatMessage(ChatRole.User, "A teraz USD?"),
        ])["messages"]!.AsArray();

        Assert.Equal(3, turns.Count);
        Assert.Equal("call_1_x", turns[1]!["content"]![0]!["id"]!.GetValue<string>());
        var user = turns[2]!["content"]!.AsArray();
        Assert.Equal("tool_result", user[0]!["type"]!.GetValue<string>());
        Assert.Equal("call_1_x", user[0]!["tool_use_id"]!.GetValue<string>());
        Assert.Equal("A teraz USD?", user[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void Replay_after_a_fallback_skips_the_blocks_of_the_model_that_refused()
    {
        JsonObject Block(string json) => JsonNode.Parse(json)!.AsObject();
        var replay = AnthropicParser.ReplayBlocks(
        [
            Block("""{"type":"thinking","thinking":"","signature":"A"}"""),
            Block("""{"type":"text","text":"Częściowa odpowiedź."}"""),
            Block("""{"type":"fallback","from":{"model":"claude-opus-5-5"},"to":{"model":"claude-opus-4-8"}}"""),
            Block("""{"type":"thinking","thinking":"","signature":"B"}"""),
            Block("""{"type":"text","text":"Odpowiedź modelu zapasowego.","citations":[{"type":"x"}]}"""),
            Block("""{"type":"text","text":""}"""),
        ]);

        Assert.Equal(3, replay.Count);
        Assert.Equal("Częściowa odpowiedź.", replay[0]!["text"]!.GetValue<string>());
        Assert.Equal("B", replay[1]!["signature"]!.GetValue<string>());
        Assert.Null(replay[2]!["citations"]);
    }

    [Fact]
    public void Fable_5_2_response_with_thinking_tokens_and_block_replay()
    {
        var response = ParseFixture("anthropic-fable-5-2.json");

        Assert.Equal("claude-fable-5-2", response.ModelId);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.False(response.IsFastSpeed());
        Assert.NotNull(response.Usage);
        Assert.Equal(529, response.Usage.InputTokenCount);
        Assert.Equal(476, response.Usage.OutputTokenCount);
        Assert.Equal(179, response.Usage.ReasoningTokenCount);

        var message = Assert.Single(response.Messages);
        Assert.Contains(message.Contents, c => c is TextReasoningContent { ProtectedData.Length: > 0 });
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.Equal("B", call.Arguments?["litera"]?.ToString());

        // Pipeline settlement: ReasoningTokenCount ≤ OutputTokenCount keeps UsageTokenSource.Provider and the full rate.
        var pricing = new ModelPricing { InputPerMillion = 8.0m, CachedInputPerMillion = 0.2m, CacheWriteInputPerMillion = 10.0m, OutputPerMillion = 40.0m };
        var route = new ModelRoute("fable", "anthropic", AnthropicProvider.Type, "claude-fable-5-2", ReasoningEffort.ExtraHigh, null, null, null, null, false, pricing)
        {
            Effort = "max",
        };
        var accounting = Ziarno.Pipeline.ChatUsageAccounting.Resolve(route, response.Usage, estimatedInput: 500, reservedOutput: 2048);
        Assert.Equal(UsageTokenSource.Provider, accounting.Source);
        Assert.Equal(179, accounting.Reasoning);
        Assert.Equal((529 * 8.0m + 476 * 40.0m) / 1_000_000m, accounting.Cost);

        var turns = Build(
        [
            new ChatMessage(ChatRole.User, "zagadka"),
            .. response.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Złoto.")]),
        ], model: "claude-fable-5-2")["messages"]!.AsArray();
        var original = JsonNode.Parse(Fixture("anthropic-fable-5-2.json"))!["content"]!;
        Assert.True(JsonNode.DeepEquals(original, turns[1]!["content"]));
    }

    [Fact]
    public void Fable_5_2_max_effort_fast_mode_tools_and_a_batch_without_speed()
    {
        var tool = AIFunctionFactory.Create((string plik) => "ok", "sprawdz", "Sprawdza plik.");
        var options = new ChatOptions
        {
            Tools = [tool, new HostedWebSearchTool()],
            ToolMode = ChatToolMode.RequireSpecific("sprawdz"),
        }.WithMaxEffort().WithSpeed("fast");

        var fable = Build([new ChatMessage(ChatRole.User, "Przejrzyj.")], options.Clone(), "models/claude-fable-5-2-20261110");
        var sonnet = Build([new ChatMessage(ChatRole.User, "Przejrzyj.")], options.Clone(), "claude-sonnet-5-5");
        var haiku = Build([new ChatMessage(ChatRole.User, "Przejrzyj.")], options.Clone(), "claude-haiku-5-5");

        Assert.Equal("max", fable["output_config"]!["effort"]!.GetValue<string>());
        Assert.Equal("fast", fable["speed"]!.GetValue<string>());
        Assert.Equal("default", fable["fallbacks"]!.GetValue<string>());
        Assert.Equal("auto", fable["tool_choice"]!["type"]!.GetValue<string>());
        Assert.Equal("web_search_20260209", fable["tools"]![1]!["type"]!.GetValue<string>());

        // Sonnet 5.5 and Haiku 5.5 support effort: max (Anthropic documentation, November 12, 2026) but have no fast mode, so no speed field
        // is sent (the API rejects speed: fast on Sonnet 5.5 with a 400).
        Assert.Equal("max", sonnet["output_config"]!["effort"]!.GetValue<string>());
        Assert.Null(sonnet["speed"]);
        Assert.Equal("max", haiku["output_config"]!["effort"]!.GetValue<string>());
        Assert.Null(haiku["speed"]);

        // The Batch API rejects speed: fast, so AnthropicBatchProvider removes it from params.
        var batchItem = AnthropicBatchProvider.Request(
            new ProviderBatchRequest("r1", [new ChatMessage(ChatRole.User, "Przejrzyj.")],
                new ChatOptions { ModelId = "claude-fable-5-2" }.WithMaxEffort().WithSpeed("fast")),
            Settings, null);
        Assert.Equal("max", batchItem["params"]!["output_config"]!["effort"]!.GetValue<string>());
        Assert.Null(batchItem["params"]!["speed"]);
    }

    [Fact]
    public void Fast_mode_applies_the_multiplier_only_when_the_provider_confirmed_fast_and_validates_configuration()
    {
        var pricing = new ModelPricing
        {
            InputPerMillion = 8.0m, CachedInputPerMillion = 0.2m, CacheWriteInputPerMillion = 10.0m, OutputPerMillion = 40.0m,
        };
        var fastJson = JsonNode.Parse(Fixture("anthropic-fable-5-2.json"))!.AsObject();
        fastJson["usage"]!["speed"] = "fast";
        using var fastDoc = JsonDocument.Parse(fastJson.ToJsonString());
        var fastResponse = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(fastDoc.RootElement)], "anthropic", "claude-fable-5-2");
        var stdResponse = ParseFixture("anthropic-fable-5-2.json");

        Assert.True(fastResponse.IsFastSpeed());
        Assert.Equal("fast", fastResponse.AdditionalProperties?[ZiarnoKeys.Speed]);
        Assert.Equal(2m * pricing.Calculate(stdResponse.Usage), pricing.Calculate(fastResponse.Usage));

        // A multi-segment response (pause_turn) whose first segment ran as fast and the second dropped to standard:
        // the 2x multiplier applies only to the tokens of the fast segment.
        using var stdDoc = JsonDocument.Parse(Fixture("anthropic-fable-5-2.json"));
        var mixedResponse = AnthropicChatClient.BuildResponse(
            [AnthropicSegment.FromJson(fastDoc.RootElement), AnthropicSegment.FromJson(stdDoc.RootElement)],
            "anthropic",
            "claude-fable-5-2");
        Assert.True(mixedResponse.IsFastSpeed());
        Assert.Equal(3m * pricing.Calculate(stdResponse.Usage), pricing.Calculate(mixedResponse.Usage));

        var bad = new ZiarnoOptions
        {
            Providers = { ["anthropic"] = new() { Type = AnthropicProvider.Type, ApiKey = "k" } },
            Models =
            {
                ["fable"] = new()
                {
                    Provider = "anthropic", Model = "claude-fable-5-2", Reasoning = "max", Speed = "turbo",
                    Pricing = new() { InputPerMillion = 8m, OutputPerMillion = 40m, FastMultiplier = 0.5m },
                },
            },
            Tasks = { ["recenzja"] = new() { Model = "fable", Speed = "express" } },
        };
        var errors = ZiarnoCatalog.Validate(bad, [AnthropicProvider.Type]);
        Assert.Contains(errors, e => e.Contains("Models:fable:Speed", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Tasks:recenzja:Speed", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("FastMultiplier", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains("Reasoning", StringComparison.Ordinal));
    }

    [Fact]
    public void Whitespace_only_text_is_not_sent_as_its_own_block()
    {
        // An assistant turn without recorded Claude blocks (a fallback model answered): "\n" next to a tool call.
        var messages = Build(
        [
            new ChatMessage(ChatRole.User, "Show the invoices."),
            new ChatMessage(ChatRole.Assistant, [new TextContent("\n"), new FunctionCallContent("c1", "list_invoices", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "INV/1/2026")]),
            new ChatMessage(ChatRole.User, [new TextContent(" \n"), new TextContent("Thank you.")]),
        ])["messages"]!.AsArray();

        var blocks = messages.SelectMany(m => m!["content"]!.AsArray()).ToList();
        var texts = blocks.Where(b => b!["type"]!.GetValue<string>() == "text").Select(b => b!["text"]!.GetValue<string>()).ToList();

        Assert.DoesNotContain(texts, text => string.IsNullOrWhiteSpace(text));   // API: "text content blocks must contain non-whitespace text"
        Assert.Contains("Show the invoices.", texts);
        Assert.Contains("Thank you.", texts);
        Assert.Contains(blocks, b => b!["type"]!.GetValue<string>() == "tool_use");
    }

    [Fact]
    public void Unfinished_pause_turn_is_reported_as_cut_off_not_complete()
    {
        // The last segment after MaxPauseContinuations is used up.
        Assert.Equal(ChatFinishReason.Length, ParseFixture("anthropic-pause-web-search.json").FinishReason);

        // A batch has no continuation, so a "succeeded" result with pause_turn is unfinished too.
        var line = "{\"custom_id\":\"a\",\"result\":{\"type\":\"succeeded\",\"message\":" + Fixture("anthropic-pause-web-search.json").Trim() + "}}";
        var result = Assert.Single(AnthropicBatchProvider.ParseResults(line, "anthropic", Model));
        Assert.Equal(ChatFinishReason.Length, result.Response!.FinishReason);
    }

    [Fact]
    public void Message_without_content_keeps_the_usage_it_was_charged_for()
    {
        var message = JsonNode.Parse(Fixture("anthropic-pause-web-search.json"))!.AsObject();
        message.Remove("content");
        var line = "{\"custom_id\":\"a\",\"result\":{\"type\":\"succeeded\",\"message\":" + message.ToJsonString() + "}}";

        var error = Assert.Single(AnthropicBatchProvider.ParseResults(line, "anthropic", Model)).Error!;

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.True(error.Data.Values.OfType<UsageDetails>().Single().InputTokenCount > 0);
    }

    [Theory]
    [InlineData("overloaded_error", LlmErrorKind.Unavailable)]
    [InlineData("rate_limit_error", LlmErrorKind.RateLimited)]
    [InlineData("invalid_request_error", LlmErrorKind.InvalidRequest)]
    public async Task Error_object_in_a_successful_response_is_an_error(string type, LlmErrorKind kind)
    {
        await using var server = new FaultyProvider(FaultyReply.Body(
            $"{{\"type\":\"error\",\"error\":{{\"type\":\"{type}\",\"message\":\"Refused\"}}}}"));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture" };
            o.Models["haiku"] = new() { Provider = "anthropic", Model = Model };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("?", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal((kind, type, "Refused"), (error.Kind, error.ProviderCode, error.ProviderMessage));
    }

    [Theory, InlineData("[]"), InlineData("\"text\""), InlineData("null")]
    public void Error_body_that_is_not_an_object_keeps_the_HTTP_classification(string body)
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);

        var error = AnthropicErrors.FromHttp(503, response.Headers, body, "anthropic", Model);

        Assert.Equal((LlmErrorKind.Unavailable, 503), (error.Kind, error.StatusCode));
    }
}

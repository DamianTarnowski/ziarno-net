using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// The <c>OpenAICompatible</c> provider without a model: building the <c>chat/completions</c> request, settings, configuration validation
/// and the cost reported by the provider in pricing. The parsers are tested on recordings in <c>ChatCompletionsParserTests</c>.
/// </summary>
public sealed class ChatCompletionsRequestTests
{
    private static ChatCompletionsSettings Settings(
        string endpoint = "https://openrouter.ai/api/v1", Dictionary<string, string>? settings = null, string? apiKey = "klucz")
    {
        var options = new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = endpoint, ApiKey = apiKey };
        foreach (var (key, value) in settings ?? [])
        {
            options.Settings[key] = value;
        }

        return ChatCompletionsSettings.From(new ProviderContext("openrouter", options, new ServiceCollection().BuildServiceProvider()));
    }

    private static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions options, ChatCompletionsSettings? settings = null, bool stream = false) =>
        ChatCompletionsRequest.Build(messages, options, settings ?? Settings(), stream);

    [Theory]
    [InlineData(ChatCompletionsRequest.ThinkingScopeKey)]
    [InlineData(ChatCompletionsRequest.ThinkingBlocksKey)]
    public void Damaged_history_with_one_half_of_the_binding_stops_sending(string key)
    {
        var broken = new ChatMessage(ChatRole.Assistant, "") { AdditionalProperties = new() { [key] = "uszkodzony zapis aplikacji" } };
        var failure = Assert.Throws<LlmException>(() => Build([broken], new ChatOptions { ModelId = "qa" },
            Settings(settings: new() { ["ThinkingBlockRevision"] = "qa-rev" })));
        Assert.Equal((LlmErrorKind.InvalidRequest, ChatRecoveryMode.Stop), (failure.Kind, failure.ChatRecovery));
    }

    [Fact]
    public void Turn_saved_as_one_message_is_sent_as_a_call_a_result_and_an_answer()
    {
        ChatMessage saved = new(ChatRole.Assistant,
            [new FunctionCallContent("c1", "price", new Dictionary<string, object?> { ["id"] = 7 }), new FunctionResultContent("c1", "12 PLN"), new TextContent("It costs 12 PLN.")]);

        var messages = Build([new(ChatRole.User, "How much?"), saved, new(ChatRole.User, "And two?")], new ChatOptions { ModelId = "qa" })["messages"]!.AsArray();

        Assert.Equal(["user", "assistant", "tool", "assistant", "user"], messages.Select(m => (string?)m!["role"]));
        Assert.Equal("It costs 12 PLN.", (string?)messages[3]!["content"]);
    }

    [Fact]
    public void Empty_user_fields_do_not_change_the_route_binding()
    {
        var settings = Settings(settings: new() { ["ThinkingBlockRevision"] = "qa-rev" });
        var options = new ChatOptions { ModelId = "qa" };
        var history = new[] { new ChatMessage(ChatRole.User, "Wejście QA.") };
        ChatCompletionsRequest.Build(history, options, settings, false, null, out var reference);
        options.AdditionalProperties = new() { ["user"] = null, ["metadata"] = null };
        ChatCompletionsRequest.Build(history, options, settings, false, null, out var empty);
        Assert.NotNull(reference);
        Assert.Equal(reference, empty);
        options.AdditionalProperties["user"] = "qa-user";
        ChatCompletionsRequest.Build(history, options, settings, false, null, out var scoped);
        Assert.NotEqual(reference, scoped);
    }

    [Theory]
    [InlineData("5m")]
    [InlineData("1h")]
    public void Cache_breakpoint_is_sent_only_on_the_marked_part_and_when_enabled_for_the_route(string ttl)
    {
        var marked = new TextContent("Warunki oferty.") { AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true } };
        ChatMessage[] history = [new(ChatRole.System, [marked, new TextContent(" Pytanie.")]), new(ChatRole.User, "Kwota?")];
        var options = new ChatOptions { ModelId = "qa" }.WithPromptCacheTtl(ttl);
        var regular = Build(history, options);
        Assert.Equal("Warunki oferty. Pytanie.", (string?)regular["messages"]![0]!["content"]);
        var configured = Build(history, options, Settings(settings: new() { ["ForwardCacheBreakpoints"] = "true" }));
        var parts = configured["messages"]![0]!["content"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.Equal("ephemeral", (string?)parts[0]!["cache_control"]!["type"]);
        Assert.Equal(ttl == "1h" ? "1h" : null, (string?)parts[0]!["cache_control"]!["ttl"]);
        Assert.Null(parts[1]!["cache_control"]);
        Assert.Equal("Kwota?", (string?)configured["messages"]![1]!["content"]);
    }

    [Fact]
    public void PDF_sends_its_own_bytes_when_enabled_and_a_file_URL_stays_unsupported()
    {
        byte[] bytes = "%PDF-1.7"u8.ToArray();
        var options = new ChatOptions { ModelId = "qa" };
        ChatMessage[] history = [new(ChatRole.User, [new DataContent(bytes, "application/pdf")])];
        Assert.Throws<NotSupportedException>(() => Build(history, options));
        var allowed = Settings(settings: new() { ["InlinePdfFiles"] = "true" });
        var file = Build(history, options, allowed)["messages"]![0]!["content"]![0]!["file"]!;
        Assert.Equal("data:application/pdf;base64," + Convert.ToBase64String(bytes), (string?)file["file_data"]);
        ChatMessage[] link = [new(ChatRole.User, [new UriContent("https://example.invalid/offer.pdf", "application/pdf")])];
        Assert.Throws<NotSupportedException>(() => Build(link, options, allowed));
    }

    [Fact]
    public void An_image_address_keeps_its_encoding()
    {
        const string address = "https://example.com/akta/Za%C5%82%C4%85cznik%201.pdf?sig=a%2Bb";
        var body = Build([new ChatMessage(ChatRole.User, [new UriContent(address, "image/png")])], new ChatOptions { ModelId = "qa" });

        Assert.Equal(address, (string?)body["messages"]![0]!["content"]![0]!["image_url"]!["url"]);
    }

    [Fact]
    public void History_with_tools_an_image_and_an_instruction()
    {
        var call = new FunctionCallContent("call_1", "kurs", new Dictionary<string, object?> { ["waluta"] = "EUR" });
        var body = Build(
        [
            new ChatMessage(ChatRole.System, "Mów krótko."),
            new ChatMessage(ChatRole.User, [new TextContent("Co tu jest?"), new DataContent(new byte[] { 1, 2, 3 }, "image/png") { AdditionalProperties = new() { [ZiarnoKeys.ImageDetail] = "low" } }]),
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("myślę"), call]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "4.27")]),
            new ChatMessage(ChatRole.User, "Dzięki"),
        ],
        new ChatOptions { ModelId = "anthropic/claude-haiku-5.5", Instructions = "Po polsku.", MaxOutputTokens = 100, Temperature = 0.2f });

        var messages = body["messages"]!.AsArray();
        Assert.Equal("anthropic/claude-haiku-5.5", body["model"]!.GetValue<string>());
        Assert.Equal(100, body["max_tokens"]!.GetValue<int>());
        Assert.Equal(["system", "system", "user", "assistant", "tool", "user"], messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal("Po polsku.", messages[0]!["content"]!.GetValue<string>());
        var image = messages[2]!["content"]![1]!;
        Assert.Equal("image_url", image["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64,AQID", image["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("low", image["image_url"]!["detail"]!.GetValue<string>());
        var assistant = messages[3]!.AsObject();
        Assert.Null(assistant["content"]);   // a call alone: content is null, and reasoning without a stored record is not sent back
        Assert.False(assistant.ContainsKey("reasoning_details"));
        Assert.Equal("""{"waluta":"EUR"}""", assistant["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("call_1", messages[4]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("4.27", messages[4]!["content"]!.GetValue<string>());
        Assert.Equal("Dzięki", messages[5]!["content"]!.GetValue<string>());   // text alone is a string, not an array of parts
        Assert.False(body.ContainsKey("stream"));
    }

    [Fact]
    public void Tool_result_put_by_the_application_into_a_user_message_goes_before_its_text()
    {
        var body = Build(
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "f", null)]),
            new ChatMessage(ChatRole.User, [new FunctionResultContent("c1", "ok"), new TextContent("dalej")]),
        ],
        new ChatOptions { ModelId = "m" });

        var messages = body["messages"]!.AsArray();
        Assert.Equal(["assistant", "tool", "user"], messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal("{}", messages[0]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
    }

    [Fact]
    public void Reasoning_details_return_only_to_the_same_provider_and_model_also_after_serialization()
    {
        const string details = """[{"type":"reasoning.text","text":"myśl","signature":"sig","format":"anthropic-claude-v1","index":0}]""";
        var assistant = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "f", new Dictionary<string, object?>())])
        {
            AdditionalProperties = new()
            {
                [ChatCompletionsRequest.ReasoningDetailsKey] = details,
                [ChatCompletionsRequest.ReasoningModelKey] = "anthropic/claude-haiku-5.5",
                [ChatCompletionsRequest.ReasoningProviderKey] = "openrouter",
            },
        };
        List<ChatMessage> history = [new(ChatRole.User, "x"), assistant, new(ChatRole.Tool, [new FunctionResultContent("c1", "1")])];

        // History from a database: AdditionalProperties values come back as JsonElement.
        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        foreach (var source in new[] { history, restored })
        {
            var same = Build(source, new ChatOptions { ModelId = "anthropic/claude-haiku-5.5" });
            Assert.Equal("sig", same["messages"]![1]!["reasoning_details"]![0]!["signature"]!.GetValue<string>());
        }

        var otherModel = Build(history, new ChatOptions { ModelId = "google/gemini-3.1-flash-lite" });
        Assert.Null(otherModel["messages"]![1]!["reasoning_details"]);

        var otherProvider = Build(history, new ChatOptions { ModelId = "anthropic/claude-haiku-5.5" }, Settings() with { ProviderName = "inny" });
        Assert.Null(otherProvider["messages"]![1]!["reasoning_details"]);
    }

    [Fact]
    public void Tools_tool_choice_and_the_last_round_without_tools()
    {
        var declaration = AIFunctionFactory.CreateDeclaration("kurs", "Kurs waluty.",
            JsonDocument.Parse("""{"type":"object","properties":{"waluta":{"type":"string"},"data":{"type":["string","null"]}},"required":["waluta"]}""").RootElement);
        var required = Build([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { ModelId = "m", Tools = [declaration], ToolMode = ChatToolMode.RequireSpecific("kurs"), AllowMultipleToolCalls = false });
        var tool = required["tools"]![0]!;
        Assert.Equal("function", tool["type"]!.GetValue<string>());
        Assert.Equal("kurs", tool["function"]!["name"]!.GetValue<string>());
        Assert.False(tool["function"]!.AsObject().ContainsKey("strict"));   // StrictTools is false by default
        Assert.Equal("kurs", required["tool_choice"]!["function"]!["name"]!.GetValue<string>());
        Assert.False(required["parallel_tool_calls"]!.GetValue<bool>());

        var strict = Build([new ChatMessage(ChatRole.User, "x")],
            new ChatOptions { ModelId = "m", Tools = [declaration], ToolMode = ChatToolMode.None },
            Settings(settings: new() { ["StrictTools"] = "true" }));
        Assert.True(strict["tools"]![0]!["function"]!["strict"]!.GetValue<bool>());
        Assert.Equal(["waluta", "data"], strict["tools"]![0]!["function"]!["parameters"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("none", strict["tool_choice"]!.GetValue<string>());

        // Some servers reject tool_choice without tool definitions, so it is not sent.
        var bare = Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "m", ToolMode = ChatToolMode.Auto });
        Assert.False(bare.ContainsKey("tool_choice"));

        Assert.Throws<NotSupportedException>(() => Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "m", Tools = [new HostedWebSearchTool()] }));
    }

    [Fact]
    public void Response_schema_json_schema_json_object_or_an_instruction()
    {
        var schema = JsonDocument.Parse("""{"$schema":"x","type":"object","properties":{"miasto":{"type":"string"}},"required":["miasto"]}""").RootElement;
        var options = new ChatOptions { ModelId = "m", Instructions = "Krótko.", ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, "Miasto!") };

        var jsonSchema = Build([new ChatMessage(ChatRole.User, "x")], options);
        var format = jsonSchema["response_format"]!;
        Assert.Equal("json_schema", format["type"]!.GetValue<string>());
        Assert.Equal("Miasto", format["json_schema"]!["name"]!.GetValue<string>());
        Assert.True(format["json_schema"]!["strict"]!.GetValue<bool>());
        Assert.False(format["json_schema"]!["schema"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal("Krótko.", jsonSchema["messages"]![0]!["content"]!.GetValue<string>());

        var jsonObject = Build([new ChatMessage(ChatRole.User, "x")], options, Settings(settings: new() { ["StructuredOutput"] = "JsonObject" }));
        Assert.Equal("json_object", jsonObject["response_format"]!["type"]!.GetValue<string>());
        var instruction = jsonObject["messages"]![0]!["content"]!.GetValue<string>();
        Assert.StartsWith("Krótko.\n\nRespond only with valid JSON", instruction, StringComparison.Ordinal);
        Assert.Contains("\"miasto\"", instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("$schema", instruction, StringComparison.Ordinal);

        var onlyInstruction = Build([new ChatMessage(ChatRole.User, "x")], options, Settings(settings: new() { ["StructuredOutput"] = "Instructions" }));
        Assert.False(onlyInstruction.ContainsKey("response_format"));
        Assert.Contains("\"miasto\"", onlyInstruction["messages"]![0]!["content"]!.GetValue<string>(), StringComparison.Ordinal);

        var plainJson = Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "m", ResponseFormat = ChatResponseFormat.Json });
        Assert.Equal("json_object", plainJson["response_format"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Reasoning_as_the_OpenRouter_object_or_reasoning_effort()
    {
        var options = new ChatOptions { ModelId = "m", Reasoning = new() { Effort = ReasoningEffort.ExtraHigh, Output = ReasoningOutput.None } };

        var openRouter = Build([new ChatMessage(ChatRole.User, "x")], options);
        Assert.Equal("xhigh", openRouter["reasoning"]!["effort"]!.GetValue<string>());
        Assert.True(openRouter["reasoning"]!["exclude"]!.GetValue<bool>());
        Assert.False(openRouter.ContainsKey("reasoning_effort"));

        var local = Build([new ChatMessage(ChatRole.User, "x")], options, Settings("http://192.168.50.10:11434/v1"));
        Assert.Equal("xhigh", local["reasoning_effort"]!.GetValue<string>());
        Assert.False(local.ContainsKey("reasoning"));

        var none = Build([new ChatMessage(ChatRole.User, "x")], options, Settings(settings: new() { ["Reasoning"] = "None" }));
        Assert.False(none.ContainsKey("reasoning"));
        Assert.False(none.ContainsKey("reasoning_effort"));

        var effort = Build([new ChatMessage(ChatRole.User, "x")], options, Settings(settings: new() { ["Reasoning"] = "Effort" }));
        Assert.Equal("xhigh", effort["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public void Stream_ExtraBody_escape_hatch_and_directly_forwarded_keys()
    {
        var settings = Settings(settings: new()
        {
            ["ExtraBody"] = """{"provider":{"order":["anthropic"],"allow_fallbacks":false},"transforms":["middle-out"]}""",
            ["MaxTokensParameter"] = "max_completion_tokens",
            ["StreamUsage"] = "true",
        });
        var options = new ChatOptions
        {
            ModelId = "m",
            MaxOutputTokens = 50,
            AdditionalProperties = new() { ["user"] = "u-1", ["provider"] = new JsonObject { ["sort"] = "price" }, ["nieznany"] = "x" },
            RawRepresentationFactory = _ => new JsonObject { ["transforms"] = null, ["seed"] = 7 },
        };
        var client = new ChatCompletionsChatClient(settings, new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>());

        var body = ChatCompletionsRequest.Build([new ChatMessage(ChatRole.User, "x")], options, settings, stream: true, client);

        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.True(body["stream_options"]!["include_usage"]!.GetValue<bool>());
        Assert.Equal(50, body["max_completion_tokens"]!.GetValue<int>());
        Assert.False(body.ContainsKey("max_tokens"));
        Assert.Equal("u-1", body["user"]!.GetValue<string>());
        Assert.False(body.ContainsKey("nieznany"));
        Assert.Equal("anthropic", body["provider"]!["order"]![0]!.GetValue<string>());   // ExtraBody merged with the key set in code
        Assert.Equal("price", body["provider"]!["sort"]!.GetValue<string>());
        Assert.False(body.ContainsKey("transforms"));   // null in the escape hatch removes the field
        Assert.Equal(7, body["seed"]!.GetValue<int>());
    }

    [Fact]
    public void HTTP_request_headers_key_and_address()
    {
        var settings = Settings(settings: new() { ["Header.X-Title"] = "Ziarno", ["Header.HTTP-Referer"] = "https://example.org" });
        using var request = settings.CreateRequest("{}", stream: true);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("Ziarno", request.Headers.GetValues("X-Title").Single());
        Assert.Equal("https://example.org", request.Headers.GetValues("HTTP-Referer").Single());
        Assert.Contains("text/event-stream", request.Headers.Accept.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("klucz", settings.ToString(), StringComparison.Ordinal);

        using var local = Settings("http://192.168.50.10:11434/v1/", apiKey: null).CreateRequest("{}", stream: false);
        Assert.Equal("http://192.168.50.10:11434/v1/chat/completions", local.RequestUri!.ToString());
        Assert.Null(local.Headers.Authorization);
    }

    [Fact]
    public void Assistant_message_with_a_call_and_its_result_together_and_an_empty_tool_schema()
    {
        var empty = AIFunctionFactory.CreateDeclaration("ping", "Bez parametrów.", JsonDocument.Parse("{}").RootElement);
        var body = Build(
        [
            new ChatMessage(new ChatRole("Developer"), "Zasady."),
            new ChatMessage(ChatRole.User, [new TextContent(""), new TextContent("Ping?")]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "ping", null), new FunctionResultContent("c1", "pong")]),
        ],
        new ChatOptions { ModelId = "m", Tools = [empty] });

        var messages = body["messages"]!.AsArray();
        Assert.Equal(["system", "user", "assistant", "tool"], messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal("Ping?", messages[1]!["content"]!.GetValue<string>());   // the empty part is skipped
        Assert.Equal("object", body["tools"]![0]!["function"]!["parameters"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Key_is_trimmed_and_the_address_in_the_description_has_no_credentials()
    {
        var settings = Settings("https://user:sekret@proxy.example/v1", apiKey: " klucz\n");
        using var request = settings.CreateRequest("{}", stream: false);
        Assert.Equal("klucz", request.Headers.Authorization!.Parameter);
        Assert.DoesNotContain("sekret", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_of_configuration_and_key()
    {
        var provider = new OpenAICompatibleProvider();
        ProviderOptions Options(string? endpoint, params (string Key, string Value)[] settings)
        {
            var options = new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = endpoint };
            foreach (var (key, value) in settings)
            {
                options.Settings[key] = value;
            }

            return options;
        }

        Assert.Empty(provider.Validate("or", Options("https://openrouter.ai/api/v1", ("Header.X-Title", "Ziarno"), ("StructuredOutput", "jsonobject"))));
        Assert.Contains(provider.Validate("or", Options(null)), e => e.Contains("no Endpoint", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("ftp://x")), e => e.Contains("HTTP(S)", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("Header.Authorization", "Bearer x"))), e => e.Contains("Authorization", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("Header.Zła nazwa", "x"))), e => e.Contains("HTTP header name", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("Header.X=Y", "x"))), e => e.Contains("HTTP header name", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("Header.X-Title", "Ziarno — Demo"))), e => e.Contains("ASCII", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x/v1?key=1")), e => e.Contains("?query", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("StructuredOutput", "Xml"))), e => e.Contains("StructuredOutput", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("Reasoning", "Max"))), e => e.Contains("Reasoning", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("MaxTokensParameter", "limit"))), e => e.Contains("MaxTokensParameter", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("ExtraBody", "[1]"))), e => e.Contains("ExtraBody", StringComparison.Ordinal));
        Assert.Contains(provider.Validate("or", Options("https://x", ("StreamUsage", "tak"))), e => e.Contains("StreamUsage", StringComparison.Ordinal));

        // Missing key: a credentials error, unless a local server explicitly does not require one.
        Assert.Single(provider.ValidateCredentials("or", Options("https://openrouter.ai/api/v1")));
        Assert.Empty(provider.ValidateCredentials("mac", Options("http://mac/v1", ("RequireApiKey", "false"))));
        Assert.Empty(provider.ValidateCredentials("or", new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "https://x", ApiKey = "k" }));
    }

    [Fact]
    public void Missing_key_at_startup_disables_the_provider_models_and_a_local_server_works()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Providers["openrouter"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = "https://openrouter.ai/api/v1" };
            o.Providers["lokalny"] = new() { Type = OpenAICompatibleProvider.Type, Endpoint = "http://127.0.0.1:1/v1", Settings = { ["RequireApiKey"] = "false" } };
            o.Models["or"] = new() { Provider = "openrouter", Model = "anthropic/claude-haiku-5.5" };
            o.Models["lok"] = new() { Provider = "lokalny", Model = "gemma4:26b", Local = true };
            o.Tasks["default"] = new() { Model = "or", Fallback = ["lok"] };
        }).AddOpenAI();
        using var host = services.BuildServiceProvider();
        var statuses = host.GetRequiredService<IZiarno>().ModelStatuses();

        Assert.Equal(ModelState.NotConfigured, statuses.Single(s => s.Model == "or").State);
        Assert.NotEqual(ModelState.NotConfigured, statuses.Single(s => s.Model == "lok").State);
    }

    [Fact]
    public void Cost_from_the_provider_response_replaces_the_rates_only_with_UseProviderCost()
    {
        var usage = new UsageDetails
        {
            InputTokenCount = 1000, OutputTokenCount = 100,
            AdditionalCounts = new() { [ZiarnoKeys.ProviderCostNanos] = 123_456 },
        };
        var rates = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 10m };
        var reported = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 10m, UseProviderCost = true };

        Assert.Equal(0.002m, rates.Calculate(usage));
        Assert.Equal(0.000123456m, reported.Calculate(usage));
        Assert.Equal(0.002m, reported.Calculate(new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 100 }));   // no provider cost: the rates apply

        // A pricing change without UseProviderCost inherits the setting from the base pricing.
        var withChange = new ModelPricing
        {
            InputPerMillion = 1m, OutputPerMillion = 10m, UseProviderCost = true,
            Changes = [new() { EffectiveFrom = DateTimeOffset.UtcNow.AddDays(-1), InputPerMillion = 2m, OutputPerMillion = 20m }],
        };
        Assert.Equal(0.000123456m, withChange.Calculate(usage));
    }
}

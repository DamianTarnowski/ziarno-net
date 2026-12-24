using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Google;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Gemini (Vertex): building requests without a network and parsing responses recorded from real gemini-3.8-flash calls
/// (live tests with ZIARNO_CAPTURE_DIR).
/// </summary>
public sealed class GeminiTests
{
    private const string Model = "gemini-3.8-flash";

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        options ??= new ChatOptions();
        options.ModelId ??= Model;
        return GeminiRequest.Build(messages, options, "vertex");
    }

    [Fact]
    public void Tool_result_and_next_user_message_in_separate_turns()
    {
        // Nudge after an empty turn: a user message directly after a tool result. Gemini 3.8 rejects them together in one turn
        // ("Requests ending with a model turn are not supported") and accepts them separately (measured live, November 2026).
        using var document = JsonDocument.Parse(Fixture("gemini-function-call.json"));
        var response = GeminiParser.Parse(document.RootElement, "vertex", Model);
        var call = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single();
        List<ChatMessage> history = [new(ChatRole.User, "Otwórz skrzynkę B.")];
        history.AddRange(response.Messages);
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Skrzynka B otwarta.")]));
        history.Add(new ChatMessage(ChatRole.User, "Napisz teraz odpowiedź."));

        var contents = Build(history)["contents"]!.AsArray();

        TestContext.Current.TestOutputHelper?.WriteLine(contents.ToJsonString());
        Assert.Equal(["user", "model", "user", "user"], contents.Select(c => c!["role"]!.GetValue<string>()));
        Assert.NotNull(Assert.Single(contents[2]!["parts"]!.AsArray())!["functionResponse"]);
        Assert.Equal("Napisz teraz odpowiedź.", Assert.Single(contents[3]!["parts"]!.AsArray())!["text"]!.GetValue<string>());

        // Results of parallel calls in separate tool messages stay in one turn (Gemini requires them together).
        List<ChatMessage> parallel =
        [
            new(ChatRole.User, "Otwórz skrzynki A i B."),
            new(ChatRole.Assistant, [new FunctionCallContent("a", "otworz_skrzynke"), new FunctionCallContent("b", "otworz_skrzynke")]),
            new(ChatRole.Tool, [new FunctionResultContent("a", "A otwarta.")]),
            new(ChatRole.Tool, [new FunctionResultContent("b", "B otwarta.")]),
        ];
        var merged = Build(parallel)["contents"]!.AsArray();
        Assert.Equal(["user", "model", "user"], merged.Select(c => c!["role"]!.GetValue<string>()));
        Assert.Equal(2, merged[2]!["parts"]!.AsArray().Count);
    }

    [Fact]
    public void Approvals_in_history_are_skipped()
    {
        // History after an approval in Suggest mode: the approval request and response stay, with the call and the result next to them.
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

        var contents = Build(history)["contents"]!.AsArray();

        Assert.Equal(["user", "model", "user", "model", "user"], contents.Select(c => c!["role"]!.GetValue<string>()));
        Assert.Equal("Jakie faktury mamy teraz?", contents[^1]!["parts"]!.AsArray()[^1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void Document_marked_for_cache_gets_a_marker_that_is_not_sent_to_Vertex()
    {
        var pdf = new DataContent(new byte[] { 0x25, 0x50, 0x44, 0x46 }, "application/pdf")
        {
            AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true },
        };
        var body = Build([new ChatMessage(ChatRole.User, [pdf, new TextContent("Przepisz strony 1–8.")])]);
        var parts = body["contents"]![0]!["parts"]!.AsArray();

        Assert.True(parts[0]![GeminiContextCache.DocumentMarker]!.GetValue<bool>());
        Assert.Null(parts[1]![GeminiContextCache.DocumentMarker]);

        // The marker read back from storage is a JsonElement.
        using var stored = JsonDocument.Parse("true");
        pdf.AdditionalProperties[ZiarnoKeys.CacheBreakpoint] = stored.RootElement.Clone();
        var restored = Build([new ChatMessage(ChatRole.User, [pdf])]);
        Assert.True(restored["contents"]![0]!["parts"]![0]![GeminiContextCache.DocumentMarker]!.GetValue<bool>());

        GeminiContextCache.StripMarkers(body);
        Assert.DoesNotContain(GeminiContextCache.DocumentMarker, body.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>Factory without a network: counts attempts to create an HTTP client (here: attempts to create a cache) and refuses.</summary>
    private sealed class CountingNoHttp : IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Calls++;
            throw new InvalidOperationException("No network.");
        }
    }

    [Fact]
    public async Task Document_cache_starts_with_the_second_request_and_never_without_an_instruction_after_the_document()
    {
        var http = new CountingNoHttp();
        var settings = new VertexSettings("vertex", "projekt", "global", "brak.json", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        var cache = new GeminiContextCache(settings, new GoogleAccessTokens(http), http);
        DataContent Pdf() => new(new byte[60_000], "application/pdf") { AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true } };
        var ct = TestContext.Current.CancellationToken;

        // The document alone, with no instruction after it: nothing would be left after cutting it out, so no cache is created even the second time.
        for (var i = 0; i < 2; i++)
        {
            var alone = Build([new ChatMessage(ChatRole.User, [Pdf()])]);
            Assert.Null(await cache.ApplyDocumentAsync(Model, alone, ct));
            Assert.DoesNotContain(GeminiContextCache.DocumentMarker, alone.ToJsonString(), StringComparison.Ordinal);
        }

        Assert.Equal(0, http.Calls);

        // A document with a window instruction: the first request has no cache, the second tries to create it (no network here, so it goes without a cache).
        for (var i = 0; i < 2; i++)
        {
            var window = Build([new ChatMessage(ChatRole.User, [Pdf(), new TextContent($"Przepisz okno {i + 1}.")])]);
            Assert.Null(await cache.ApplyDocumentAsync(Model, window, ct));
            Assert.Equal(i, http.Calls);
        }
    }

    [Fact]
    public void Response_with_function_call_and_thought_signature()
    {
        using var document = JsonDocument.Parse(Fixture("gemini-function-call.json"));

        var response = GeminiParser.Parse(document.RootElement, "vertex", Model);

        var message = Assert.Single(response.Messages);
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.Equal("call_2278164", call.CallId);
        Assert.Equal("B", ((JsonElement)call.Arguments!["litera"]!).GetString());
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.True(response.Usage!.ReasoningTokenCount > 0);
        Assert.True(response.Usage.OutputTokenCount >= response.Usage.ReasoningTokenCount);
    }

    [Fact]
    public void Recorded_turn_returns_with_its_signature_verbatim_and_the_result_with_the_same_id()
    {
        var fixture = Fixture("gemini-function-call.json");
        using var document = JsonDocument.Parse(fixture);
        var response = GeminiParser.Parse(document.RootElement, "vertex", Model);
        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();

        var contents = Build(
        [
            new ChatMessage(ChatRole.User, "zagadka"),
            .. response.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "W skrzynce jest złoto.")]),
        ])["contents"]!.AsArray();

        var recorded = JsonNode.Parse(fixture)!["candidates"]![0]!["content"]!["parts"];
        Assert.Equal("model", contents[1]!["role"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(recorded, contents[1]!["parts"]));
        var functionResponse = contents[2]!["parts"]![0]!["functionResponse"]!;
        Assert.Equal("call_2278164", functionResponse["id"]!.GetValue<string>());
        Assert.Equal("otworz_skrzynke", functionResponse["name"]!.GetValue<string>());
        Assert.Equal("W skrzynce jest złoto.", functionResponse["response"]!["output"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stream_with_function_call_assembles_a_turn_with_signature()
    {
        var state = new GeminiStreamState("vertex", Model);
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Fixture("gemini-function-call.sse")));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "vertex", Model, TestContext.Current.CancellationToken))
        {
            updates.AddRange(state.Apply(data));
        }

        updates.Add(state.Complete());
        var response = updates.ToChatResponse();

        var message = Assert.Single(response.Messages);
        Assert.Equal("otworz_skrzynke", Assert.Single(message.Contents.OfType<FunctionCallContent>()).Name);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        var parts = JsonNode.Parse((string)message.AdditionalProperties![GeminiRequest.ContentKey]!)!.AsArray();
        Assert.Contains(parts, p => p?["thoughtSignature"] is not null);
        Assert.NotNull(response.Usage);
    }

    [Fact]
    public void Google_Search_gives_citations()
    {
        using var document = JsonDocument.Parse(Fixture("gemini-google-search.json"));

        var response = GeminiParser.Parse(document.RootElement, "vertex", Model);

        Assert.Contains(response.Messages[0].Contents, c => c.Annotations?.OfType<CitationAnnotation>().Any(a => a.Url is not null) == true);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    [Fact]
    public void System_instructions_are_merged_and_consecutive_user_turns_joined()
    {
        var body = Build(
        [
            new ChatMessage(ChatRole.System, "Jesteś księgową."),
            new ChatMessage(ChatRole.User, "Pierwsze."),
            new ChatMessage(ChatRole.User, "Drugie."),
        ],
        new ChatOptions { Instructions = "Odpowiadaj krótko." });

        Assert.Equal("Odpowiadaj krótko.\n\nJesteś księgową.", body["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        var contents = body["contents"]!.AsArray();
        Assert.Single(contents);
        Assert.Equal(2, contents[0]!["parts"]!.AsArray().Count);
    }

    [Fact]
    public void Call_without_a_recorded_turn_gets_a_placeholder_signature_and_the_local_id_is_not_sent_back()
    {
        var contents = Build(
        [
            new ChatMessage(ChatRole.User, "?"),
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent(GeminiRequest.LocalCallPrefix + "1", "a"),
                new FunctionCallContent("call_9", "b"),
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(GeminiRequest.LocalCallPrefix + "1", "x"), new FunctionResultContent("call_9", "y")]),
        ])["contents"]!.AsArray();

        var parts = contents[1]!["parts"]!.AsArray();
        Assert.Equal(GeminiRequest.SkipSignature, parts[0]!["thoughtSignature"]!.GetValue<string>());
        Assert.Null(parts[1]!["thoughtSignature"]);
        Assert.Null(parts[0]!["functionCall"]!["id"]);
        Assert.Equal("call_9", parts[1]!["functionCall"]!["id"]!.GetValue<string>());
        var responses = contents[2]!["parts"]!.AsArray();
        Assert.Null(responses[0]!["functionResponse"]!["id"]);
        Assert.Equal("a", responses[0]!["functionResponse"]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("gemini-3.8-flash", ReasoningEffort.None, "thinkingLevel", "low")]
    [InlineData("gemini-3.6-flash", ReasoningEffort.None, "thinkingLevel", "minimal")] // 3.6 accepts "minimal", 3.7+ does not
    [InlineData("gemini-3.6-flash", ReasoningEffort.Low, "thinkingLevel", "low")]
    [InlineData("gemini-3.1-flash-lite", ReasoningEffort.None, "thinkingLevel", "minimal")]
    [InlineData("gemini-4-carbon", ReasoningEffort.None, "thinkingLevel", "low")]
    [InlineData("gemini-4-carbon", ReasoningEffort.Medium, "thinkingLevel", "medium")]
    [InlineData("gemini-4-carbon", ReasoningEffort.ExtraHigh, "thinkingLevel", "high")]
    [InlineData("gemini-4-argon", ReasoningEffort.ExtraHigh, "thinkingLevel", "high")]
    [InlineData("gemini-4-neon", ReasoningEffort.None, "thinkingLevel", "low")]
    [InlineData("gemini-4-neon", ReasoningEffort.ExtraHigh, "thinkingLevel", "xhigh")]
    [InlineData("gemini-helium", ReasoningEffort.None, "thinkingLevel", "minimal")] // the only one of the Gemini 4 family that accepts "minimal"
    [InlineData("gemini-helium", ReasoningEffort.ExtraHigh, "thinkingLevel", "xhigh")]
    [InlineData("gemini-2.5-flash", ReasoningEffort.None, "thinkingBudget", "0")]
    public void Thinking_level_depends_on_the_model_family(string model, ReasoningEffort effort, string key, string expected)
    {
        var thinking = GeminiRequest.Thinking(model, new ReasoningOptions { Effort = effort })!;

        Assert.Equal(expected, thinking[key]!.ToString());
    }

    [Theory]
    [InlineData("global", "aiplatform.googleapis.com", "https://aiplatform.googleapis.com/v1/projects/proj/locations/global/publishers/google/models/gemini-4-carbon:generateContent")]
    [InlineData("eu", "aiplatform.eu.rep.googleapis.com", "https://aiplatform.eu.rep.googleapis.com/v1/projects/proj/locations/eu/publishers/google/models/gemini-4-carbon:generateContent")]
    [InlineData("EU", "aiplatform.eu.rep.googleapis.com", "https://aiplatform.eu.rep.googleapis.com/v1/projects/proj/locations/eu/publishers/google/models/gemini-4-carbon:generateContent")]
    [InlineData("us", "aiplatform.us.rep.googleapis.com", "https://aiplatform.us.rep.googleapis.com/v1/projects/proj/locations/us/publishers/google/models/gemini-4-carbon:generateContent")]
    [InlineData("europe-west4", "europe-west4-aiplatform.googleapis.com", "https://europe-west4-aiplatform.googleapis.com/v1/projects/proj/locations/europe-west4/publishers/google/models/gemini-4-carbon:generateContent")]
    public void Vertex_host_and_model_address_for_eu_us_multi_regions_and_regions(string location, string expectedHost, string expectedUri)
    {
        var settings = new VertexSettings("vertex", "proj", location, "brak.json", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        Assert.Equal(expectedHost, settings.Host);
        Assert.Equal(expectedUri, settings.ModelUri("gemini-4-carbon", "generateContent").ToString());
        Assert.StartsWith($"https://{expectedHost}/v1/projects/proj/locations/{location.ToLowerInvariant()}/cachedContents", settings.CachedContentsUri.ToString(), StringComparison.Ordinal);
        Assert.Equal($"projects/proj/locations/{location.ToLowerInvariant()}/publishers/google/models/gemini-4-carbon", settings.ModelResource("gemini-4-carbon"));
    }

    [Fact]
    public void Gemini_4_carbon_skips_sampling_parameters_and_explicit_context_cache()
    {
        var samplingOptions = new ChatOptions
        {
            ModelId = "gemini-4-carbon",
            MaxOutputTokens = 1024,
            Temperature = 0.2f,
            TopP = 0.9f,
            TopK = 40,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium },
        };

        var carbonBody = GeminiRequest.Build([new ChatMessage(ChatRole.User, "Przejrzyj kod.")], samplingOptions, "vertex");
        var generation = carbonBody["generationConfig"]!.AsObject();
        Assert.Equal(1024, generation["maxOutputTokens"]!.GetValue<int>());
        Assert.Equal("medium", generation["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
        Assert.Null(generation["temperature"]);
        Assert.Null(generation["topP"]);
        Assert.Null(generation["topK"]);

        // The RawRepresentationFactory escape hatch can still force a parameter when the client is passed.
        var dummyClient = new TestChatClient();
        samplingOptions.RawRepresentationFactory = _ => new JsonObject { ["generationConfig"] = new JsonObject { ["temperature"] = 1.0 } };
        var overridden = GeminiRequest.Build([new ChatMessage(ChatRole.User, "Przejrzyj kod.")], samplingOptions, "vertex", dummyClient);
        Assert.Equal(1.0, overridden["generationConfig"]!["temperature"]!.GetValue<double>());

        // For comparison: Gemini 3.8 Flash still sends temperature/topP/topK.
        var flashBody = GeminiRequest.Build(
            [new ChatMessage(ChatRole.User, "Przejrzyj kod.")],
            new ChatOptions { ModelId = "gemini-3.8-flash", Temperature = 0.2f, TopP = 0.9f, TopK = 40 },
            "vertex");
        Assert.NotNull(flashBody["generationConfig"]!["temperature"]);
        Assert.NotNull(flashBody["generationConfig"]!["topP"]);
        Assert.NotNull(flashBody["generationConfig"]!["topK"]);
    }

    [Fact]
    public async Task Gemini_4_carbon_does_not_create_cachedContents_but_removes_document_markers()
    {
        var http = new CountingNoHttp();
        var settings = new VertexSettings("vertex", "projekt", "eu", "brak.json", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), CacheInstructionsAboveChars: 100);
        var cache = new GeminiContextCache(settings, new GoogleAccessTokens(http), http);
        var ct = TestContext.Current.CancellationToken;

        Assert.False(GeminiContextCache.SupportsExplicitCache("gemini-4-carbon"));
        Assert.False(GeminiContextCache.SupportsExplicitCache("models/gemini-4-carbon"));
        Assert.False(GeminiContextCache.SupportsExplicitCache("projects/p/locations/eu/publishers/google/models/gemini-4-carbon"));
        Assert.False(GeminiContextCache.SupportsExplicitCache("gemini-4-argon"));
        Assert.True(GeminiContextCache.SupportsExplicitCache("gemini-3.8-flash"));
#pragma warning disable ZIARNO019
        Assert.Equal("europe-west4", GoogleVideoProvider.ResolveVideoLocation(null, "eu"));
        Assert.Equal("us-central1", GoogleVideoProvider.ResolveVideoLocation(null, "us"));
        Assert.Equal("us-central1", GoogleVideoProvider.ResolveVideoLocation(null, "global"));
        Assert.Equal("eu", GoogleVideoProvider.ResolveVideoLocation("EU", "global"));
#pragma warning restore ZIARNO019

        var sysBody = GeminiRequest.Build(
            [new ChatMessage(ChatRole.User, "Pytanie")],
            new ChatOptions { ModelId = "gemini-4-carbon", Instructions = new string('I', 500) },
            "vertex");
        Assert.Null(await cache.ApplyAsync("gemini-4-carbon", sysBody, ct));
        Assert.Equal(0, http.Calls);

        DataContent Pdf() => new(new byte[60_000], "application/pdf") { AdditionalProperties = new() { [ZiarnoKeys.CacheBreakpoint] = true } };
        for (var i = 0; i < 2; i++)
        {
            var docBody = GeminiRequest.Build(
                [new ChatMessage(ChatRole.User, [Pdf(), new TextContent($"Okno {i + 1}")])],
                new ChatOptions { ModelId = "gemini-4-carbon" },
                "vertex");
            Assert.Null(await cache.ApplyDocumentAsync("gemini-4-carbon", docBody, ct));
            Assert.DoesNotContain(GeminiContextCache.DocumentMarker, docBody.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(0, http.Calls);
        }
    }

    [Fact]
    public void Gemini_4_carbon_response_with_function_call_and_thought_signature_returns_verbatim()
    {
        var fixture = Fixture("gemini-4-carbon-function-call.json");
        using var document = JsonDocument.Parse(fixture);

        var response = GeminiParser.Parse(document.RootElement, "vertex", "gemini-4-carbon");

        var message = Assert.Single(response.Messages);
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.Equal("call_6009326436273444439", call.CallId);
        Assert.Equal("B", ((JsonElement)call.Arguments!["litera"]!).GetString());
        Assert.Equal("gemini-4-carbon", response.ModelId);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal(102, response.Usage!.InputTokenCount);
        Assert.Equal(28, response.Usage.OutputTokenCount);
        Assert.Equal(130, response.Usage.TotalTokenCount);

        var replayOptions = new ChatOptions { ModelId = "gemini-4-carbon" };
        var contents = GeminiRequest.Build(
        [
            new ChatMessage(ChatRole.User, "Otwórz skrzynkę B."),
            .. response.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "W skrzynce jest złoto.")]),
        ], replayOptions, "vertex")["contents"]!.AsArray();

        var recorded = JsonNode.Parse(fixture)!["candidates"]![0]!["content"]!["parts"];
        Assert.True(JsonNode.DeepEquals(recorded, contents[1]!["parts"]));
        Assert.Equal("call_6009326436273444439", contents[2]!["parts"]![0]!["functionResponse"]!["id"]!.GetValue<string>());
    }

    private sealed class TestChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public void Tools_and_response_schema_as_JSON_Schema()
    {
        var tool = AIFunctionFactory.Create((string miasto) => "słonecznie", "pogoda", "Prognoza.");

        var body = Build(
            [new ChatMessage(ChatRole.User, "?")],
            new ChatOptions
            {
                Tools = [tool, new HostedWebSearchTool()],
                ToolMode = ChatToolMode.RequireSpecific("pogoda"),
                ResponseFormat = ChatResponseFormat.ForJsonSchema<ResponsesRequestTests.Zamowienie>(),
            });

        Assert.Equal("pogoda", body["tools"]![0]!["functionDeclarations"]![0]!["name"]!.GetValue<string>());
        Assert.NotNull(body["tools"]![0]!["functionDeclarations"]![0]!["parametersJsonSchema"]);
        Assert.NotNull(body["tools"]![1]!["googleSearch"]);
        Assert.Equal("ANY", body["toolConfig"]!["functionCallingConfig"]!["mode"]!.GetValue<string>());
        Assert.Equal("pogoda", body["toolConfig"]!["functionCallingConfig"]!["allowedFunctionNames"]![0]!.GetValue<string>());
        Assert.Equal("application/json", body["generationConfig"]!["responseMimeType"]!.GetValue<string>());
        Assert.NotNull(body["generationConfig"]!["responseJsonSchema"]);
    }

    [Theory]
    [InlineData("OTHER")]
    [InlineData("MALFORMED_RESPONSE")]
    public void Response_stopped_by_Gemini_is_a_transient_error_and_not_the_full_content(string finish)
    {
        var recorded = JsonNode.Parse(Fixture("gemini-text-after-limit.json"))!;
        recorded["candidates"]![0]!["finishReason"] = finish;
        var json = recorded.ToJsonString();

        using var document = JsonDocument.Parse(json);
        var error = Assert.Throws<LlmException>(() => GeminiParser.Parse(document.RootElement, "vertex", Model));
        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Equal(finish, error.ProviderCode);
        Assert.True(error.IsTransient);

        var state = new GeminiStreamState("vertex", Model);
        Assert.NotEmpty(state.Apply(json).ToList());
        Assert.Equal(finish, Assert.Throws<LlmException>(() => state.Complete()).ProviderCode);
    }

    [Theory]
    [InlineData("gemini-4-neon", "off", true)]
    [InlineData("gemini-helium", "off", true)]
    [InlineData("gemini-helium", null, false)]
    [InlineData("gemini-3.8-flash", "off", false)]
    public void Prompt_cache_off_disables_cache_writes_in_the_Gemini_4_family(string model, string? ttl, bool sent)
    {
        var options = new ChatOptions { ModelId = model };
        if (ttl is not null)
        {
            options.AdditionalProperties = new() { [ZiarnoKeys.PromptCacheTtl] = ttl };
        }

        Assert.Equal(sent ? "OFF" : null, (string?)Build([new ChatMessage(ChatRole.User, "x")], options)["cacheControl"]?["mode"]);
    }

    [Fact]
    public void Gemini_helium_belongs_to_the_Gemini_4_family()
    {
        Assert.True(GeminiRequest.IsGemini4("gemini-helium"));
        Assert.False(GeminiContextCache.SupportsExplicitCache("gemini-helium"));
    }

    [Theory]
    [InlineData(ZiarnoLanguage.English, "content not attached", "attached.")]
    [InlineData(ZiarnoLanguage.Polish, "treść niedołączona", "Załączono")]
    public void File_given_by_address_in_a_tool_result_does_not_disappear_silently(ZiarnoLanguage language, string expected, string falseClaim)
    {
        using var _ = ZiarnoTexts.Use(language);
        var contents = Build(
        [
            new ChatMessage(ChatRole.User, "Show the contract."),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "contract", new Dictionary<string, object?>())]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", new List<AIContent> { new UriContent("gs://bucket/contract.pdf", "application/pdf") })]),
        ])["contents"]!.AsArray();

        var output = contents[2]!["parts"]![0]!["functionResponse"]!["response"]!["output"]!.GetValue<string>();

        Assert.Contains("gs://bucket/contract.pdf", output, StringComparison.Ordinal);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.DoesNotContain(falseClaim, output, StringComparison.Ordinal);   // the request carries no file
    }

    private static ChatResponse Streamed(params string[] chunks)
    {
        var state = new GeminiStreamState("vertex", Model);
        List<ChatResponseUpdate> updates = [.. chunks.SelectMany(state.Apply)];
        updates.Add(state.Complete());
        return updates.ToChatResponse();
    }

    /// <summary>Some proxies write every missing field as <c>null</c>; such a field means the same as no field.</summary>
    [Fact]
    public void Null_objects_mean_missing_ones_and_do_not_erase_the_usage()
    {
        var recorded = JsonNode.Parse(Fixture("gemini-text-after-limit.json"))!;
        recorded["candidates"]![0]!["groundingMetadata"] = null;
        var empty = JsonNode.Parse("""{"candidates":[{"content":null,"groundingMetadata":null}],"usageMetadata":null}""")!.ToJsonString();
        using var whole = JsonDocument.Parse(recorded.ToJsonString());

        var expected = GeminiParser.Parse(whole.RootElement, "vertex", Model);
        var streamed = Streamed(recorded.ToJsonString(), empty);

        Assert.NotEmpty(expected.Text);
        Assert.Equal(expected.Text, streamed.Text);
        Assert.Equal((expected.Usage!.InputTokenCount, expected.Usage.OutputTokenCount, expected.Usage.ReasoningTokenCount, expected.Usage.TotalTokenCount),
            (streamed.Usage!.InputTokenCount, streamed.Usage.OutputTokenCount, streamed.Usage.ReasoningTokenCount, streamed.Usage.TotalTokenCount));
        Assert.NotNull(streamed.Usage.TotalTokenCount);

        recorded["usageMetadata"] = null;
        using var unknown = JsonDocument.Parse(recorded.ToJsonString());
        Assert.Null(GeminiParser.Parse(unknown.RootElement, "vertex", Model).Usage);
    }

    [Fact]
    public void Unspecified_finish_reason_does_not_end_a_stream()
    {
        var recorded = JsonNode.Parse(Fixture("gemini-text-after-limit.json"))!;
        recorded["candidates"]![0]!["finishReason"] = "FINISH_REASON_UNSPECIFIED";
        var state = new GeminiStreamState("vertex", Model);
        Assert.NotEmpty(state.Apply(recorded.ToJsonString()));

        Assert.Equal(LlmErrorKind.Unavailable, Assert.Throws<LlmException>(state.Complete).Kind);
    }

    /// <summary>Google leaves out a counter equal to zero, for example when the output limit ended the turn while the model was thinking.</summary>
    [Theory]
    [InlineData(752, 549L)]
    [InlineData(774, null)]   // the total says that something is missing
    [InlineData(null, null)]
    public void Output_of_a_turn_that_only_thought_is_known_when_the_total_confirms_it(int? total, long? output)
    {
        var recorded = JsonNode.Parse(Fixture("gemini-function-call.json"))!;
        recorded["candidates"] = JsonNode.Parse("""[{"finishReason":"MAX_TOKENS"}]""");
        var usage = recorded["usageMetadata"]!.AsObject();
        usage.Remove("candidatesTokenCount");
        usage.Remove("totalTokenCount");
        if (total is { } known)
        {
            usage["totalTokenCount"] = known;
        }

        using var document = JsonDocument.Parse(recorded.ToJsonString());

        Assert.Equal((203L, 549L, output), (GeminiParser.Parse(document.RootElement, "vertex", Model) is { Usage: { } u } ? (u.InputTokenCount, u.ReasoningTokenCount, u.OutputTokenCount) : default));
    }

    /// <summary>Pass-through options also as plain objects and after the options have been serialized, as for OpenAI.</summary>
    [Fact]
    public void Pass_through_options_do_not_have_to_be_json_nodes()
    {
        var options = new ChatOptions
        {
            ModelId = Model,
            AdditionalProperties = new()
            {
                ["cachedContent"] = "cachedContents/abc",
                ["labels"] = new Dictionary<string, object?> { ["app"] = "shop" },
                ["safetySettings"] = JsonDocument.Parse("""[{"category":"HARM_CATEGORY_HARASSMENT","threshold":"BLOCK_ONLY_HIGH"}]""").RootElement,
            },
        };

        var body = GeminiRequest.Build([new(ChatRole.User, "x")], options, "vertex");

        Assert.Equal(("cachedContents/abc", "shop", "BLOCK_ONLY_HIGH"),
            ((string?)body["cachedContent"], (string?)body["labels"]!["app"], (string?)body["safetySettings"]![0]!["threshold"]));
    }
}

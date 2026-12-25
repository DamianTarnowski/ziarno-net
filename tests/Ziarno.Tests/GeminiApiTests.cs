using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The Gemini API with a key: address and header, differences in the request content, token counting, batch embeddings and classification
/// of 429 limits, on recordings of real responses (<c>Fixtures/gemini-api</c>, <c>Fixtures/google-errors</c>; captured with
/// ZIARNO_CAPTURE_DIR and probes in November 2026 on a free tier key) and on <see cref="FaultyProvider"/>.
/// </summary>
public sealed class GeminiApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>
    /// The moment (UTC) of recording the daily limit of gemini-3.6-flash (<c>retryDelay</c> 34134 s → 08:00 UTC = midnight PST).
    /// </summary>
    private static readonly DateTimeOffset Recorded = new(2026, 11, 6, 22, 31, 6, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddZiarno(configure).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static void GeminiApi(ZiarnoOptions o, string name, string url, string model = "gemini-3.6-flash")
    {
        o.Providers[name] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "klucz-" + name, Endpoint = url + "v1beta", TimeoutSeconds = 10 };
        o.Models[name] = new() { Provider = name, Model = model, Reasoning = "low" };
    }

    // ------------------------------------------------------------ classification of 429

    [Fact]
    public void Daily_limit_is_an_exhausted_quota_until_renewal_without_retries()
    {
        var error = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-per-day.json"), "gemini", "gemini-3.6-flash", new Clock(Recorded));

        Assert.Equal(LlmErrorKind.QuotaExhausted, error.Kind);
        Assert.False(error.IsTransient);
        Assert.Equal("GenerateRequestsPerDayPerProjectPerModel-FreeTier", error.ProviderCode);
        Assert.Equal(Recorded.AddSeconds(34134), error.QuotaResetAt);
        Assert.Contains("Daily limit", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", error.Message, StringComparison.Ordinal);   // the list of exceeded limits from Google's message: only the first line
        Assert.False(RetryPolicy.ShouldRetry(error, 0, new RetryOptions(), out _));

        // A model not available in the free tier: a limit of 0 per minute and per day at once; the daily one wins.
        var zero = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-per-day-limit-0.json"), "gemini", "gemini-3.1-pro-preview", new Clock(Recorded));
        Assert.Equal(LlmErrorKind.QuotaExhausted, zero.Kind);
        Assert.Equal(Recorded.AddSeconds(34894), zero.QuotaResetAt);
    }

    [Fact]
    public void Per_minute_limit_is_transient_with_retryDelay_as_Retry_After()
    {
        var error = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-per-minute.json"), "gemini", "gemini-3.6-flash");

        Assert.Equal(LlmErrorKind.RateLimited, error.Kind);
        Assert.Equal(TimeSpan.FromSeconds(57), error.RetryAfter);
        Assert.Null(error.QuotaResetAt);
        Assert.Equal("GenerateRequestsPerMinutePerProjectPerModel-FreeTier", error.ProviderCode);
        Assert.True(RetryPolicy.ShouldRetry(error, 0, new RetryOptions(), out var delay));
        Assert.Equal(TimeSpan.FromSeconds(57), delay);

        // A wait limit shorter than retryDelay: failover right away, as with Retry-After.
        Assert.False(RetryPolicy.ShouldRetry(error, 0, new RetryOptions { MaxRetryAfterSeconds = 30 }, out _));

        // A 429 without details (the Gemini API with Google Search in November 2026; usual for Vertex) is transient, without Retry-After.
        var bare = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-no-details.json"), "gemini", "gemini-3.6-flash");
        Assert.Equal(LlmErrorKind.RateLimited, bare.Kind);
        Assert.Null(bare.RetryAfter);
        Assert.Null(bare.QuotaResetAt);
    }

    [Fact]
    public void Vertex_429_without_details_and_missing_billing_are_classified_as_before()
    {
        // The shape of a Vertex 429 (shared throughput, no details) and a recording of 403 BILLING_DISABLED.
        var vertex = GoogleErrors.FromHttp(429, null,
            """{"error":{"code":429,"message":"Resource exhausted. Please try again later.","status":"RESOURCE_EXHAUSTED"}}""", "vertex", "gemini-3.8-flash");
        Assert.Equal(LlmErrorKind.RateLimited, vertex.Kind);
        Assert.Null(vertex.QuotaResetAt);

        var billing = GoogleErrors.FromHttp(403, null, Fixture("images/vertex-count-tokens-billing-disabled.json"), "vertex", "gemini-3.1-flash-image");
        Assert.Equal(LlmErrorKind.QuotaExhausted, billing.Kind);
        Assert.Null(billing.QuotaResetAt);
    }

    [Fact]
    public void Invalid_Gemini_API_key_means_no_access_and_not_an_invalid_request()
    {
        // The Gemini API answers an invalid key with 400 INVALID_ARGUMENT and the reason API_KEY_INVALID (recorded in November 2026). The status
        // alone would give InvalidRequest (no failover); the key is at fault, so it is Unauthorized: a fallback model and the longest break.
        var error = GoogleErrors.FromHttp(400, null, Fixture("google-errors/gemini-api-400-invalid-key.json"), "gemini", "gemini-3.6-flash");

        Assert.Equal((LlmErrorKind.Unauthorized, "API_KEY_INVALID"), (error.Kind, error.ProviderCode));
    }

    [Theory]
    [InlineData("2026-11-06T22:18:25Z", "2026-11-07T08:00:00Z")]  // PST (UTC−8), consistent with the retryDelay of the recording
    [InlineData("2026-07-01T12:00:00Z", "2026-07-02T07:00:00Z")]   // PDT (UTC−7)
    [InlineData("2026-11-07T07:59:59Z", "2026-11-07T08:00:00Z")]
    [InlineData("2026-03-08T07:30:00Z", "2026-03-08T08:00:00Z")]   // March 7, 23:30 PST → midnight of March 8 is still in PST (the change is at 2:00)
    public void Pacific_time_midnight(string now, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            GoogleErrors.NextPacificMidnight(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Without_retryDelay_the_daily_limit_lasts_until_Pacific_midnight()
    {
        var body = Fixture("google-errors/gemini-api-429-per-day.json");
        var node = JsonNode.Parse(body)!;
        var details = node["error"]!["details"]!.AsArray();
        details.Remove(details.Single(d => (string?)d!["@type"] == "type.googleapis.com/google.rpc.RetryInfo"));

        var error = GoogleErrors.FromHttp(429, null, node.ToJsonString(), "gemini", "gemini-3.6-flash", new Clock(Recorded));

        Assert.Equal(new DateTimeOffset(2026, 11, 7, 8, 0, 0, TimeSpan.Zero), error.QuotaResetAt);

        // A short retryDelay with a daily violation (not observed in practice) does not shorten the block below Pacific midnight.
        details.Add(JsonNode.Parse("""{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"45s"}"""));
        var shortDelay = GoogleErrors.FromHttp(429, null, node.ToJsonString(), "gemini", "gemini-3.6-flash", new Clock(Recorded));
        Assert.Equal(new DateTimeOffset(2026, 11, 7, 8, 0, 0, TimeSpan.Zero), shortDelay.QuotaResetAt);
    }

    [Fact]
    public void Daily_limit_extends_an_open_circuit_breaker_but_not_for_embeddings_without_a_breaker()
    {
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 1, BreakSeconds = 60 }, new Clock(Recorded));
        var daily = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-per-day.json"), "gemini", "gemini-3.6-flash", new Clock(Recorded));

        health.Failure("gflash", new LlmException(LlmErrorKind.ServerError, "503"));
        Assert.Equal(Recorded.AddSeconds(60), health.Snapshot(["gflash"])[0].SkippedUntil);
        health.Failure("gflash", daily);   // during a short break (a call without a fallback)
        Assert.Equal(Recorded.AddSeconds(34134), health.Snapshot(["gflash"])[0].SkippedUntil);

        health.Failure("embeddings:default", daily, breaker: false);
        Assert.NotEqual(ModelState.Skipped, health.Snapshot(["embeddings:default"])[0].State);
    }

    [Fact]
    public void Error_in_a_stream_has_the_same_classification_as_HTTP()
    {
        var state = new GeminiStreamState("gemini", "gemini-3.6-flash");
        var chunk = Fixture("google-errors/gemini-api-429-per-day.json").ReplaceLineEndings("");

        var error = Assert.Throws<LlmException>(() => state.Apply(chunk).ToList());

        Assert.Equal((LlmErrorKind.QuotaExhausted, "GenerateRequestsPerDayPerProjectPerModel-FreeTier"), (error.Kind, error.ProviderCode));
        Assert.NotNull(error.QuotaResetAt);
        var key = Assert.Throws<LlmException>(() => state.Apply(Fixture("google-errors/gemini-api-400-invalid-key.json").ReplaceLineEndings("")).ToList());
        Assert.Equal(LlmErrorKind.Unauthorized, key.Kind);
    }

    [Fact]
    public void Circuit_breaker_holds_the_model_until_the_daily_limit_renews_longer_than_MaxBreakSeconds()
    {
        var health = new ModelHealth(new FailoverOptions { MaxBreakSeconds = 900 }, new Clock(Recorded));
        var error = GoogleErrors.FromHttp(429, null, Fixture("google-errors/gemini-api-429-per-day.json"), "gemini", "gemini-3.6-flash", new Clock(Recorded));

        health.Failure("gflash", error);

        var status = health.Snapshot(["gflash"])[0];
        Assert.Equal(ModelState.Skipped, status.State);
        Assert.Equal(Recorded.AddSeconds(34134), status.SkippedUntil);

        // Exhausted funds without a date: the longest break (MaxBreakSeconds).
        health.Failure("inny", new LlmException(LlmErrorKind.QuotaExhausted, "billing"));
        Assert.Equal(Recorded.AddSeconds(900), health.Snapshot(["inny"])[0].SkippedUntil);
    }

    [Fact]
    public async Task Daily_limit_takes_one_request_then_the_fallback_and_the_next_call_skips_the_model()
    {
        await using var daily = new FaultyProvider(FaultyReply.Status(429, Fixture("google-errors/gemini-api-429-per-day.json")));
        await using var backup = new FaultyProvider(FaultyReply.Body(Fixture("gemini-api/text.json")));
        using var host = Host(o =>
        {
            GeminiApi(o, "glowny", daily.Url);
            GeminiApi(o, "zapas", backup.Url, "gemini-3.7-flash");
            o.Tasks["default"] = new() { Model = "glowny", Fallback = ["zapas"] };
        });
        var ai = host.GetRequiredService<IZiarno>();

        var first = await ai.Chat().GetResponseAsync("Trzy największe miasta Polski?", cancellationToken: TestContext.Current.CancellationToken);
        var second = await ai.Chat().GetResponseAsync("I jeszcze raz?", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(("zapas", "zapas"), (first.GetModelAlias(), second.GetModelAlias()));
        Assert.Single(daily.Requests);   // no retries, and the second call skips the main model (circuit breaker until renewal)
        var status = Assert.Single(ai.ModelStatuses(), s => s.Model == "glowny");
        Assert.Equal((ModelState.Skipped, LlmErrorKind.QuotaExhausted), (status.State, status.LastErrorKind));
        Assert.True(status.SkippedUntil > DateTimeOffset.UtcNow.AddHours(9), $"{status.SkippedUntil}");
    }

    // ------------------------------------------------------------ request and responses

    [Fact]
    public async Task Models_address_key_header_and_response_from_a_recording()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("gemini-api/text.json")));
        using var host = Host(o =>
        {
            GeminiApi(o, "gemini", server.Url);
            o.Tasks["default"] = new() { Model = "gemini" };
        });
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                ["safetySettings"] = JsonNode.Parse("""[{"category":"HARM_CATEGORY_HARASSMENT","threshold":"BLOCK_ONLY_HIGH","method":"SEVERITY"}]"""),
                ["labels"] = JsonNode.Parse("""{"app":"ziarno"}"""),
            },
        };

        var response = await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Trzy największe miasta Polski?", options, TestContext.Current.CancellationToken);

        var request = Assert.Single(server.Requests);
        Assert.Equal("/v1beta/models/gemini-3.6-flash:generateContent", request.Path);
        Assert.Equal("klucz-gemini", request.Headers["x-goog-api-key"]);
        Assert.False(request.Headers.ContainsKey("authorization"));
        var body = JsonNode.Parse(request.Body)!;
        Assert.Null(body["safetySettings"]![0]!["method"]);   // Gemini API: 400 "Unknown name "method"" (probed in November 2026)
        Assert.Equal("BLOCK_ONLY_HIGH", (string?)body["safetySettings"]![0]!["threshold"]);
        Assert.Equal("ziarno", (string?)body["labels"]!["app"]);   // the Gemini API accepts labels
        Assert.Equal("Warszawa, Kraków, Wrocław", response.Text);
        Assert.Equal((14L, 273L, 268L), (response.Usage!.InputTokenCount!.Value, response.Usage.OutputTokenCount!.Value, response.Usage.ReasoningTokenCount!.Value));
        Assert.Equal("gemini-3.6-flash", response.ModelId);
    }

    [Fact]
    public async Task A_deleted_context_cache_is_dropped_and_the_question_goes_without_it()
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body("{\"name\":\"cachedContents/1\"}"),
            FaultyReply.Status(403, "{\"error\":{\"code\":403,\"message\":\"CachedContent not found (or permission denied)\",\"status\":\"PERMISSION_DENIED\"}}"),
            FaultyReply.Body(Fixture("gemini-api/text.json")),
            FaultyReply.Body("{\"name\":\"cachedContents/2\"}"),
            FaultyReply.Body(Fixture("gemini-api/text.json")));
        using var host = CachingHost(server.Url);
        var chat = host.GetRequiredService<IZiarno>().Chat("t");
        var options = new ChatOptions { Instructions = new string('I', 500) };

        await chat.GetResponseAsync("First question", options, Ct);
        await chat.GetResponseAsync("Second question", options, Ct);

        Assert.Equal([null, "cachedContents/1", null, null, "cachedContents/2"],
            server.Requests.Select(request => (string?)JsonNode.Parse(request.Body)!["cachedContent"]));
        Assert.NotNull(JsonNode.Parse(server.Requests[2].Body)!["systemInstruction"]);
    }

    [Fact]
    public async Task A_context_cache_given_by_the_application_is_not_replaced()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("gemini-api/text.json")));
        using var host = CachingHost(server.Url);

        await host.GetRequiredService<IZiarno>().Chat("t").GetResponseAsync("Question about a document", new ChatOptions
        {
            Instructions = new string('I', 500), AdditionalProperties = new() { ["cachedContent"] = "cachedContents/akta" },
        }, Ct);

        var body = JsonNode.Parse(Assert.Single(server.Requests).Body)!;
        Assert.Equal("cachedContents/akta", (string?)body["cachedContent"]);
        Assert.NotNull(body["systemInstruction"]);
    }

    private static ServiceProvider CachingHost(string url) => Host(o =>
    {
        GeminiApi(o, "gemini", url);
        o.Providers["gemini"].Settings["CacheInstructionsAboveChars"] = "100";
        o.Tasks["t"] = new() { Model = "gemini", MaxRetries = 0 };
    });

    [Theory]
    [InlineData("https://example.com/akta/Za%C5%82%C4%85cznik%201.pdf?sig=a%2Bb")]
    [InlineData("gs://kubel/akta/Załącznik 1.pdf")]
    public void A_file_address_reaches_Gemini_as_given(string address)
    {
        var body = GeminiRequest.Build([new ChatMessage(ChatRole.User, [new UriContent(address, "application/pdf")])], new ChatOptions { ModelId = "gemini-3.6-flash" }, "vertex");

        Assert.Equal(address, (string?)body["contents"]![0]!["parts"]![0]!["fileData"]!["fileUri"]);
    }

    [Fact]
    public void Cloud_Storage_file_is_rejected_right_away()
    {
        var body = GeminiRequest.Build([new ChatMessage(ChatRole.User, [new UriContent("gs://kubel/plik.pdf", "application/pdf"), new TextContent("Streść.")])],
            new ChatOptions { ModelId = "gemini-3.6-flash" }, "gemini");

        var error = Assert.Throws<NotSupportedException>(() => GeminiRequest.AdaptForGeminiApi(body, "gemini"));
        Assert.Contains("Cloud Storage", error.Message, StringComparison.Ordinal);

        // A Files API address passes unchanged.
        var files = GeminiRequest.Build([new ChatMessage(ChatRole.User, [new UriContent("https://generativelanguage.googleapis.com/v1beta/files/abc", "application/pdf")])],
            new ChatOptions { ModelId = "gemini-3.6-flash" }, "gemini");
        GeminiRequest.AdaptForGeminiApi(files, "gemini");
    }

    [Fact]
    public void Stream_with_a_function_call_and_a_signature_from_a_recording()
    {
        var state = new GeminiStreamState("gemini", "gemini-3.6-flash");
        var updates = new List<ChatResponseUpdate>();
        foreach (var line in Fixture("gemini-api/function-call.sse").Split('\n'))
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                updates.AddRange(state.Apply(line["data: ".Length..]));
            }
        }

        updates.Add(state.Complete());
        var response = updates.ToChatResponse();

        var call = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal(("pobierz_kurs", "call_5013432577832909577", "EUR"), (call.Name, call.CallId, call.Arguments!["waluta"]?.ToString()));
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal((260L, 107L, 88L), (response.Usage!.InputTokenCount!.Value, response.Usage.OutputTokenCount!.Value, response.Usage.ReasoningTokenCount!.Value));

        // The turn goes back word for word in the next round, with the thought signature, but only to the same provider and model.
        List<ChatMessage> history = [new(ChatRole.User, "Kurs EUR?"), .. response.Messages, new(ChatRole.Tool, [new FunctionResultContent(call.CallId, 4.2735m)])];
        var replay = GeminiRequest.Build(history, new ChatOptions { ModelId = "gemini-3.6-flash" }, "gemini")["contents"]![1]!["parts"]![0]!;
        Assert.StartsWith("EsIDCr8D", (string?)replay["thoughtSignature"], StringComparison.Ordinal);
        var other = GeminiRequest.Build(history, new ChatOptions { ModelId = "gemini-3.6-flash" }, "vertex")["contents"]![1]!["parts"]![0]!;
        Assert.Equal(GeminiRequest.SkipSignature, (string?)other["thoughtSignature"]);
    }

    [Fact]
    public void Token_counting_in_generateContentRequest_as_in_the_recording()
    {
        var settings = new VertexSettings("gemini", "", "global", "", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10),
            ApiKey: "k", ApiBase: new Uri("https://generativelanguage.googleapis.com/v1beta/"));
        List<ChatMessage> messages = [new(ChatRole.User, "Ile złotych to 250 EUR? Odpowiedz krótko, bez narzędzi, jeśli możesz.")];
        var options = new ChatOptions
        {
            ModelId = "gemini-3.6-flash",
            Instructions = "Jesteś asystentem księgowym. Odpowiadaj krótko, po polsku.",
            MaxOutputTokens = 400,
            Reasoning = new() { Effort = ReasoningEffort.Low },
        };

        var body = GeminiTokenCountProvider.GeminiApiBody(messages, options, settings, null);

        // Content accepted by countTokens in November 2026 (48 tokens = promptTokenCount of the call); generationConfig stays outside it
        // (at the top level it causes a 400).
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("gemini-api/count-tokens.request.json")), body), body.ToJsonString());
        Assert.Equal(48, GeminiTokenCountProvider.Parse(Fixture("gemini-api/count-tokens.json"), "gemini", "gemini-3.6-flash"));
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.6-flash:countTokens", settings.ModelUri("gemini-3.6-flash", "countTokens").ToString());
    }

    [Fact]
    public async Task Embeddings_batchEmbedContents_batch_as_in_the_recording()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("gemini-api/embed-batch.json")));
        using var host = Host(o =>
        {
            o.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "k", Endpoint = server.Url + "v1beta" };
            o.Embeddings["default"] = new() { Provider = "gemini", Model = "gemini-embedding-2", Dimensions = 1536 };
        });
        var query = new EmbeddingGenerationOptions { AdditionalProperties = new() { [ZiarnoKeys.EmbeddingTask] = ZiarnoKeys.EmbeddingQuery } };

        var result = await host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["Gdzie drzemie kot?"], query, TestContext.Current.CancellationToken);

        var request = Assert.Single(server.Requests);
        Assert.Equal("/v1beta/models/gemini-embedding-2:batchEmbedContents", request.Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("gemini-api/embed-batch.request.json")), JsonNode.Parse(request.Body)), request.Body);
        Assert.Equal(1536, Assert.Single(result).Vector.Length);
        Assert.InRange(System.Numerics.Tensors.TensorPrimitives.Norm(result[0].Vector.Span), 0.99f, 1.01f);
        Assert.True(result.Usage?.InputTokenCount > 0);
    }

    [Fact]
    public void Embedding_batches_hold_at_most_100_texts()
    {
        var body = VertexEmbeddingGenerator.BatchBody("models/gemini-embedding-2", [.. Enumerable.Range(0, 3).Select(i => $"t{i}")], "RETRIEVAL_DOCUMENT", 768);
        Assert.Equal(3, body["requests"]!.AsArray().Count);
        Assert.All(body["requests"]!.AsArray(), r => Assert.Equal(("models/gemini-embedding-2", "RETRIEVAL_DOCUMENT", 768),
            ((string?)r!["model"], (string?)r["taskType"], (int)r["outputDimensionality"]!)));
        Assert.Equal(100, VertexEmbeddingGenerator.GeminiApiBatchLimit);
    }
}

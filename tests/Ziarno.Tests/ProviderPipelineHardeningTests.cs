using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Regression tests for provider deadlines (30 November 2026, 1 December 2026, 1 January 2027) and for the robustness of the transport,
/// the parsers and the chat pipeline.
/// </summary>
public sealed class ProviderPipelineHardeningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GoogleAccessTokens_parallel_start_without_a_race_and_classification_of_429_408_timeout_and_invalid_JSON()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ziarno-tests-adc-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempFile, """
                {
                  "type": "authorized_user",
                  "client_id": "test-client",
                  "client_secret": "test-secret",
                  "refresh_token": "test-refresh",
                  "token_uri": "https://oauth2.example.test/token"
                }
                """, Ct);

            // 1. Parallel cold start: 16 threads, exactly 1 OAuth request, no ArgumentOutOfRangeException.
            var oauthCalls = 0;
            var clock = new MutableClock(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero));
            var tokens = new GoogleAccessTokens(new StubHttpFactory(async (_, ct) =>
            {
                if (Interlocked.Increment(ref oauthCalls) > 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                await Task.Delay(25, ct);
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"ya29.test-token-123","expires_in":3600}""");
            }), clock);

            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => tokens.GetTokenAsync(tempFile, Ct)));
            Assert.Equal(1, oauthCalls);
            Assert.All(results, t => Assert.Equal("ya29.test-token-123", t));

            // An early refresh can fail temporarily. Wait 30 seconds, but never reuse the last 30 seconds of validity.
            clock.UtcNow += TimeSpan.FromMinutes(55);
            Assert.Equal(results[0], await tokens.GetTokenAsync(tempFile, Ct));
            clock.UtcNow += TimeSpan.FromSeconds(29);
            Assert.Equal(results[0], await tokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(2, oauthCalls);
            clock.UtcNow += TimeSpan.FromSeconds(1);
            Assert.Equal(results[0], await tokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(3, oauthCalls);
            clock.UtcNow += TimeSpan.FromMinutes(4);
            var tooLate = await Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(LlmErrorKind.Unavailable, tooLate.Kind);
            Assert.Equal(4, oauthCalls);

            // 2. HTTP 429 with Retry-After -> RateLimited (not a hard Unauthorized).
            var rateLimitedTokens = new GoogleAccessTokens(new StubHttpFactory((_, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"rate_limit"}""", Encoding.UTF8, "application/json"),
                };
                resp.Headers.Add("Retry-After", "7");
                return Task.FromResult(resp);
            }), clock);
            var ex429 = await Assert.ThrowsAsync<LlmException>(() => rateLimitedTokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(LlmErrorKind.RateLimited, ex429.Kind);
            Assert.Equal(429, ex429.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(7), ex429.RetryAfter);

            // 3. HTTP 408 -> Timeout.
            var timeoutHttpTokens = new GoogleAccessTokens(new StubHttpFactory((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestTimeout) { Content = new StringContent("") })), clock);
            var ex408 = await Assert.ThrowsAsync<LlmException>(() => timeoutHttpTokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(LlmErrorKind.Timeout, ex408.Kind);

            // 4. HTTP 200 with HTML instead of JSON -> LlmException(ServerError), not a raw JsonException.
            var htmlTokens = new GoogleAccessTokens(new StubHttpFactory((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>502</html>", Encoding.UTF8, "text/html") })), clock);
            var exHtml = await Assert.ThrowsAsync<LlmException>(() => htmlTokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(LlmErrorKind.ServerError, exHtml.Kind);

            // 5. HttpClient timeout (TaskCanceledException without cancellation by the caller) -> LlmException(Timeout).
            var clientTimeoutTokens = new GoogleAccessTokens(new StubHttpFactory((_, _) =>
                Task.FromException<HttpResponseMessage>(new TaskCanceledException("HttpClient timeout"))), clock);
            var exTimeout = await Assert.ThrowsAsync<LlmException>(() => clientTimeoutTokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(LlmErrorKind.Timeout, exTimeout.Kind);

            // 6. expires_in = 0 does not throw ArgumentOutOfRangeException and forces a refresh.
            var zeroCalls = 0;
            var zeroLifetimeTokens = new GoogleAccessTokens(new StubHttpFactory((_, _) =>
            {
                var n = Interlocked.Increment(ref zeroCalls);
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $"{{\"access_token\":\"ya29.tok-{n}\",\"expires_in\":0}}"));
            }), clock);
            Assert.Equal("ya29.tok-1", await zeroLifetimeTokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal("ya29.tok-2", await zeroLifetimeTokens.GetTokenAsync(tempFile, Ct));
            Assert.Equal(2, zeroCalls);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task StreamReaders_consumer_pause_between_events_does_not_trigger_the_network_idle_timeout()
    {
        // The first packet holds two SSE events; the consumer pauses on the first event for longer than the idle timeout (80 ms),
        // then reads the second event from the buffer and the third one from the next network read.
        var chunk1 = Encoding.UTF8.GetBytes("data: {\"n\":1}\n\ndata: {\"n\":2}\n\n");
        var chunk2 = Encoding.UTF8.GetBytes("data: {\"n\":3}\n\n");
        using var stream = new ChunkedStream(chunk1, chunk2);

        var received = new List<string>();
        await foreach (var evt in StreamReaders.ReadServerSentEventsAsync(
            stream, TimeSpan.FromMilliseconds(80), "test", "model", Ct))
        {
            received.Add(evt);
            if (received.Count == 1)
            {
                await Task.Delay(160, Ct);
            }
        }

        Assert.Equal(["{\"n\":1}", "{\"n\":2}", "{\"n\":3}"], received);
    }

    [Fact]
    public async Task FallbackChatClient_hedging_does_not_log_the_raw_user_identifier_on_BudgetExceeded()
    {
        const string secretUser = "tajny-uzytkownik-jan-kowalski-rodo";
        var logs = new CollectingLogger();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(new SingleLoggerFactory(logs));
        services.AddSingleton<IZiarnoProvider>(new StubHedgedProvider(secretUser));
        services.AddZiarno(o =>
        {
            o.Providers["stub"] = new ProviderOptions { Type = "StubHedged" };
            o.Models["m1"] = new ModelOptions { Provider = "stub", Model = "fail-budget" };
            o.Models["m2"] = new ModelOptions { Provider = "stub", Model = "ok" };
            o.Tasks["hedged"] = new TaskOptions
            {
                Model = "m1",
                Fallback = ["m2"],
                HedgeAfterSeconds = 0.05,
            };
        });

        await using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        var reply = await ai.Chat("hedged").GetResponseAsync("hej", cancellationToken: Ct);
        Assert.Equal("ok", reply.Text);

        var streamed = new StringBuilder();
        await foreach (var update in ai.Chat("hedged").GetStreamingResponseAsync("hej", cancellationToken: Ct))
        {
            streamed.Append(update.Text);
        }

        Assert.Equal("ok-stream", streamed.ToString());
        Assert.NotEmpty(logs.Messages);
        Assert.Contains(logs.Messages, m => m.Contains("budget", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logs.Messages, m => m.Contains(secretUser, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RoundTimeoutChatClient_does_not_turn_a_real_503_with_a_status_into_Timeout()
    {
        var route = new ModelRoute("m1", "openai", "OpenAI", "gpt-6-luna", null, null, null, null, null, false, null);
        var inner = new DelayedHttp503ChatClient();
        var client = new RoundTimeoutChatClient(inner, TimeSpan.FromMilliseconds(50), route, "zadanie");

        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "test")], cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.Unavailable, ex.Kind);
        Assert.Equal(503, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(4), ex.RetryAfter);
    }

    [Fact]
    public async Task Anthropic_IsSpeedRejected_catches_fast_mode_and_crossing_midnight_on_1_12_2026_removes_speed()
    {
        var beta400 = new LlmException(
            LlmErrorKind.InvalidRequest,
            "anthropic (claude-opus-4-8): HTTP 400: Unexpected value(s) 'fast-mode-2026-02-01' for the 'anthropic-beta' header",
            "anthropic",
            "claude-opus-4-8",
            statusCode: 400);
        Assert.True(AnthropicErrors.IsSpeedRejected(beta400));

        // Errors of another kind, or a provider name that merely contains "fast-mode", must not cause speed to be removed.
        var wrongKind = new LlmException(
            LlmErrorKind.ContextTooLong,
            "anthropic-fast-mode (claude-opus-4-8): prompt exceeds context window",
            "anthropic-fast-mode",
            "claude-opus-4-8",
            statusCode: 400)
        {
            ProviderMessage = "prompt exceeds context window",
        };
        Assert.False(AnthropicErrors.IsSpeedRejected(wrongKind));

        var providerNameOnly = new LlmException(
            LlmErrorKind.InvalidRequest,
            "anthropic-fast-mode (claude-opus-4-8): HTTP 400: missing required field messages",
            "anthropic-fast-mode",
            "claude-opus-4-8",
            statusCode: 400)
        {
            ProviderMessage = "missing required field messages",
        };
        Assert.False(AnthropicErrors.IsSpeedRejected(providerNameOnly));

        // 1. Crossing 2026-12-01T00:00:00Z during a pause_turn continuation removes speed and the beta header.
        var clock = new MutableClock(new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero));
        var recordedBodies = new List<string>();
        var recordedBetas = new List<string[]>();
        var callIndex = 0;

        var settings = new AnthropicSettings(
            "anthropic", new Uri("https://api.anthropic.com/"), "test-key", "2026-10-21",
            PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        var client = new AnthropicChatClient(settings, new StubHttpFactory(async (req, ct) =>
        {
            recordedBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            recordedBetas.Add(req.Headers.TryGetValues("anthropic-beta", out var values) ? [.. values] : []);
            var n = Interlocked.Increment(ref callIndex);
            if (n == 1)
            {
                // The clock jumps past midnight UTC on 1 December 2026 before the pause_turn continuation.
                clock.UtcNow = new DateTimeOffset(2026, 12, 1, 0, 0, 1, TimeSpan.Zero);
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "id": "msg_1",
                      "type": "message",
                      "role": "assistant",
                      "model": "claude-opus-4-8",
                      "stop_reason": "pause_turn",
                      "content": [{"type": "text", "text": "czesc1 "}],
                      "usage": {"input_tokens": 10, "output_tokens": 5}
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "msg_2",
                  "type": "message",
                  "role": "assistant",
                  "model": "claude-opus-4-8",
                  "stop_reason": "end_turn",
                  "content": [{"type": "text", "text": "czesc2"}],
                  "usage": {"input_tokens": 12, "output_tokens": 6}
                }
                """);
        }), time: clock);

        var options = new ChatOptions { ModelId = "claude-opus-4-8" }.WithSpeed("fast");
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hej")], options, Ct);

        Assert.Equal("czesc1 czesc2", response.Text);
        Assert.Equal(2, recordedBodies.Count);
        Assert.Contains("\"speed\":\"fast\"", recordedBodies[0], StringComparison.Ordinal);
        Assert.Contains(AnthropicModels.FastModeBeta, recordedBetas[0]);
        Assert.DoesNotContain("\"speed\"", recordedBodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain(AnthropicModels.FastModeBeta, recordedBetas[1]);

        // 2. A 400 rejection with 'fast-mode-2026-02-01' in the message is retried automatically without speed.
        var retryClock = new MutableClock(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        var retryCalls = 0;
        var retryBodies = new List<string>();
        var retryClient = new AnthropicChatClient(settings, new StubHttpFactory(async (req, ct) =>
        {
            retryBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (Interlocked.Increment(ref retryCalls) == 1)
            {
                return JsonResponse(HttpStatusCode.BadRequest, """
                    {"type":"error","error":{"type":"invalid_request_error","message":"Unexpected value(s) 'fast-mode-2026-02-01' for the 'anthropic-beta' header"}}
                    """);
            }

            return JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "msg_ok",
                  "type": "message",
                  "role": "assistant",
                  "model": "claude-opus-4-8",
                  "stop_reason": "end_turn",
                  "content": [{"type": "text", "text": "odpowiedz"}],
                  "usage": {"input_tokens": 10, "output_tokens": 5}
                }
                """);
        }), time: retryClock);

        var recovered = await retryClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hej")], options, Ct);
        Assert.Equal("odpowiedz", recovered.Text);
        Assert.Equal(2, retryCalls);
        Assert.Contains("\"speed\":\"fast\"", retryBodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"speed\"", retryBodies[1], StringComparison.Ordinal);

        // 3. Ziarno does not remove an explicit speed set in RawRepresentationFactory after midnight on 1 December 2026.
        var rawClock = new MutableClock(new DateTimeOffset(2026, 12, 1, 0, 5, 0, TimeSpan.Zero));
        var rawBodies = new List<string>();
        var rawClient = new AnthropicChatClient(settings, new StubHttpFactory(async (req, ct) =>
        {
            rawBodies.Add(await req.Content!.ReadAsStringAsync(ct));
            return JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "msg_raw",
                  "type": "message",
                  "role": "assistant",
                  "model": "claude-opus-4-8",
                  "stop_reason": "end_turn",
                  "content": [{"type": "text", "text": "raw-ok"}],
                  "usage": {"input_tokens": 10, "output_tokens": 5}
                }
                """);
        }), time: rawClock);

        var rawOptions = new ChatOptions
        {
            ModelId = "claude-opus-4-8",
            RawRepresentationFactory = _ => new JsonObject { ["speed"] = "fast" },
        };
        var rawReply = await rawClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hej")], rawOptions, Ct);
        Assert.Equal("raw-ok", rawReply.Text);
        Assert.Single(rawBodies);
        Assert.Contains("\"speed\":\"fast\"", rawBodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task VertexEmbeddingGenerator_stops_parallel_calls_after_the_first_429_and_validates_the_number_of_predict_vectors()
    {
        var tokenSource = new StaticGoogleTokenSource();
        var tokens = new GoogleAccessTokens(new StubHttpFactory((_, _) => throw new InvalidOperationException()), TimeProvider.System, tokenSource);
        var providerOpts = new ProviderOptions
        {
            Type = GoogleProvider.VertexType,
            Settings =
            {
                ["TokenSource"] = "Application",
                ["ProjectId"] = "test-project",
                ["Location"] = "global",
            },
        };
        var settings = VertexSettings.From(new ProviderContext("vertex", providerOpts, new ServiceCollection().BuildServiceProvider()));

        // 1. Fail-fast on 429 in parallel embedContent (gemini-embedding-2): not all 40 requests are sent.
        var attempts = 0;
        var routeEmbed = new EmbeddingRoute("emb", "vertex", GoogleProvider.VertexType, "gemini-embedding-2", null, 128, false, null);
        var generator = new VertexEmbeddingGenerator(settings, routeEmbed, tokens, new StubHttpFactory(async (_, ct) =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n == 1)
            {
                return JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"quota exceeded","status":"RESOURCE_EXHAUSTED"}}""");
            }

            await Task.Delay(150, ct);
            return JsonResponse(HttpStatusCode.OK, """{"embedding":{"values":[1.0,0.0]},"usageMetadata":{"promptTokenCount":2}}""");
        }));

        var inputs = Enumerable.Range(0, 40).Select(i => $"tekst-{i}").ToArray();
        var ex429 = await Assert.ThrowsAsync<LlmException>(() => generator.GenerateAsync(inputs, cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.RateLimited, ex429.Kind);
        Assert.True(attempts < 20, $"Expected a fail-fast stop (<20 requests), but {attempts} were made.");

        // 2. PredictAsync with fewer vectors than texts gives LlmException(ServerError) instead of NullReferenceException.
        var routePredict = new EmbeddingRoute("pred", "vertex", GoogleProvider.VertexType, "text-embedding-005", 2, 128, false, null);
        var predictGenerator = new VertexEmbeddingGenerator(settings, routePredict, tokens, new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {"predictions":[{"embeddings":{"values":[1.0,0.0],"statistics":{"token_count":2}}}]}
                """))));

        var exCount = await Assert.ThrowsAsync<LlmException>(() =>
            predictGenerator.GenerateAsync(["pierwszy", "drugi"], cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.ServerError, exCount.Kind);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task Vertex_predict_count_is_incomplete_if_the_number_of_results_is_wrong(int returned, int requested)
    {
        var route = new EmbeddingRoute("emb", "vertex", GoogleProvider.VertexType, "text-embedding-005", null, 128, false, null);
        var (reply, count) = RecordedPredictions(returned);
        var generator = new VertexEmbeddingGenerator(VertexWithApplicationTokens(), route, ApplicationTokens(), new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, reply.ToJsonString()))));

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            generator.GenerateAsync(Enumerable.Repeat("text", requested), cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        var usage = Assert.Single(error.Data.Values.OfType<UsageDetails>());
        Assert.Null(usage.InputTokenCount);
        Assert.Null(usage.TotalTokenCount);
        Assert.Equal(returned == 0 ? (long?)null : returned * count, usage.AdditionalCounts?[ZiarnoKeys.EmbeddingProviderInputTokens]);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    public async Task Vertex_predict_accepts_whole_token_counts_even_in_decimal_notation(double fraction)
    {
        var route = new EmbeddingRoute("emb", "vertex", GoogleProvider.VertexType, "text-embedding-005", null, 128, false, null);
        var (reply, count) = RecordedPredictions(2);
        reply["predictions"]![1]!["embeddings"]!["statistics"]!["token_count"] =
            JsonNode.Parse((count + fraction).ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        var generator = new VertexEmbeddingGenerator(VertexWithApplicationTokens(), route, ApplicationTokens(), new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, reply.ToJsonString()))));

        var result = await generator.GenerateAsync(["one", "two"], cancellationToken: Ct);

        Assert.Equal(2, result.Count);
        if (fraction == 0)
        {
            Assert.Equal(2 * count, result.Usage!.InputTokenCount);
        }
        else
        {
            Assert.Null(result.Usage!.InputTokenCount);
            Assert.Equal(count, result.Usage.AdditionalCounts![ZiarnoKeys.EmbeddingProviderInputTokens]);
        }
    }

    private static (JsonObject Reply, long Count) RecordedPredictions(int returned)
    {
        var recording = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "vertex-embed-content.json")))!;
        var count = recording["usageMetadata"]!["promptTokenCount"]!.GetValue<long>();
        var predictions = new JsonArray();
        for (var i = 0; i < returned; i++)
        {
            var embedding = recording["embedding"]!.DeepClone();
            embedding["statistics"] = new JsonObject { ["token_count"] = count };
            predictions.Add(new JsonObject { ["embeddings"] = embedding });
        }

        return (new JsonObject { ["predictions"] = predictions }, count);
    }

    private static VertexSettings VertexWithApplicationTokens() => VertexSettings.From(new ProviderContext("vertex", new ProviderOptions
    {
        Type = GoogleProvider.VertexType,
        Settings = { ["TokenSource"] = "Application", ["ProjectId"] = "test-project", ["Location"] = "global" },
    }, new ServiceCollection().BuildServiceProvider()));

    private static GoogleAccessTokens ApplicationTokens() =>
        new(new StubHttpFactory((_, _) => throw new InvalidOperationException()), TimeProvider.System, new StaticGoogleTokenSource());

    [Theory]
    [InlineData("gemini-embedding-2", 3, "[1.0,0.0]")]          // a different size than requested
    [InlineData("gemini-embedding-2", null, "[]")]
    [InlineData("gemini-embedding-2", null, "[1.0,1e39]")]      // outside the range of a float: infinity
    [InlineData("text-embedding-005", 3, "[1.0,0.0]")]
    [InlineData("text-embedding-005", null, "[1.0,1e39]")]
    public async Task Vertex_rejects_an_unusable_vector(string model, int? dimensions, string values)
    {
        var route = new EmbeddingRoute("emb", "vertex", GoogleProvider.VertexType, model, dimensions, 128, false, null);
        var embedding = $"{{\"values\":{values},\"statistics\":{{\"token_count\":2}}}}";
        var generator = new VertexEmbeddingGenerator(VertexWithApplicationTokens(), route, ApplicationTokens(), new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, model.StartsWith("text-", StringComparison.Ordinal)
                ? $"{{\"predictions\":[{{\"embeddings\":{embedding}}}]}}"
                : $"{{\"embedding\":{embedding},\"usageMetadata\":{{\"promptTokenCount\":2}}}}"))));

        var error = await Assert.ThrowsAsync<LlmException>(() => WithRetryLayer(generator).GenerateAsync(["text"], cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Equal(2, Billed(error).InputTokenCount);   // the provider counted the answer, whatever the vector looks like
    }

    [Fact]
    public async Task Vertex_rejects_vectors_of_different_sizes_in_one_call()
    {
        var sent = 0;
        var route = new EmbeddingRoute("emb", "vertex", GoogleProvider.VertexType, "gemini-embedding-2", null, 128, false, null);
        var generator = new VertexEmbeddingGenerator(VertexWithApplicationTokens(), route, ApplicationTokens(), new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, Interlocked.Increment(ref sent) == 1
                ? "{\"embedding\":{\"values\":[1.0,0.0]},\"usageMetadata\":{\"promptTokenCount\":2}}"
                : "{\"embedding\":{\"values\":[1.0,0.0,0.0]},\"usageMetadata\":{\"promptTokenCount\":3}}"))));

        var error = await Assert.ThrowsAsync<LlmException>(() => WithRetryLayer(generator).GenerateAsync(["one", "two"], cancellationToken: Ct));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Equal(5, Billed(error).InputTokenCount);
    }

    /// <summary>Corrupt a second copy of the recorded Vertex reply and remove its usage.</summary>
    [Fact]
    public async Task Vertex_answer_with_a_bad_vector_and_no_token_count_leaves_the_usage_incomplete()
    {
        var recording = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "vertex-embed-content.json"));
        var damaged = JsonNode.Parse(recording)!.AsObject();
        var count = damaged["usageMetadata"]!["promptTokenCount"]!.GetValue<long>();
        damaged.Remove("usageMetadata");
        damaged["embedding"]!["values"] = new JsonArray();
        var sent = 0;
        var route = new EmbeddingRoute("emb", "vertex", GoogleProvider.VertexType, "gemini-embedding-2", null, 1, false, null);
        var generator = new VertexEmbeddingGenerator(VertexWithApplicationTokens(), route, ApplicationTokens(), new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, Interlocked.Increment(ref sent) == 1 ? recording : damaged.ToJsonString()))));

        var error = await Assert.ThrowsAsync<LlmException>(() => WithRetryLayer(generator).GenerateAsync(["one", "two"], cancellationToken: Ct));

        var usage = Billed(error);
        Assert.Null(usage.InputTokenCount);
        Assert.Equal(count, usage.AdditionalCounts![ZiarnoKeys.EmbeddingProviderInputTokens]);
    }

    /// <summary>The layer that turns the progress of a failed call into the usage for the cost layer; no retries.</summary>
    private static RetryingEmbeddingGenerator WithRetryLayer(IEmbeddingGenerator<string, Embedding<float>> generator) => new(generator, new RetryOptions { MaxRetries = 0 });

    private static UsageDetails Billed(Exception error) => Assert.IsType<UsageDetails>(Assert.Single(error.Data.Values.Cast<object>()));

    [Fact]
    public async Task Vertex_token_count_with_tools_reports_its_estimated_part()
    {
        var counter = new GeminiTokenCountProvider(VertexWithApplicationTokens(), ApplicationTokens(), new StubHttpFactory((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"totalTokens\":100}"))), null);
        Task<ProviderTokenCount> Count(params AITool[] tools) => counter.CountInputTokensAsync(
            [new(ChatRole.User, "text")], new() { ModelId = "gemini-3.8-flash", Tools = tools }, Ct);

        Assert.Equal(new ProviderTokenCount(100), await Count());
        Assert.Equal(new ProviderTokenCount(100 + GeminiTokenCountProvider.UncountedTokensPerTool, GeminiTokenCountProvider.UncountedTokensPerTool),
            await Count(AIFunctionFactory.Create((int a) => a, "echo")));
    }

    [Fact]
    public void ProviderHttp_RetryAfter_rejects_Infinity_NaN_and_overflow()
    {
        foreach (var bad in new[] { "Infinity", "-Infinity", "NaN", "1e20", "-5" })
        {
            using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.Add("retry-after-ms", bad);
            Assert.Null(ProviderHttp.RetryAfter(response.Headers));
        }

        using var ok = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        ok.Headers.Add("retry-after-ms", "250");
        Assert.Equal(TimeSpan.FromMilliseconds(250), ProviderHttp.RetryAfter(ok.Headers));
    }

    [Fact]
    public void ResponsesParser_Int_and_GeminiParser_Long_tolerate_null_and_non_numbers()
    {
        using var responsesDoc = JsonDocument.Parse("""
            {
              "id": "resp_1",
              "model": "gpt-6.1-sol-eu",
              "status": "completed",
              "output": [
                {
                  "type": "message",
                  "id": "msg_1",
                  "role": "assistant",
                  "content": [
                    {
                      "type": "output_text",
                      "text": "Źródło.",
                      "annotations": [
                        {
                          "type": "url_citation",
                          "url": "https://example.test",
                          "title": "Przykład",
                          "start_index": null,
                          "end_index": "nie-liczba"
                        }
                      ]
                    }
                  ]
                }
              ],
              "usage": { "input_tokens": 5, "output_tokens": 3 }
            }
            """);
        var parsed = ResponsesParser.Parse(responsesDoc.RootElement, "azure", "gpt-6.1-sol-eu");
        Assert.Equal("Źródło.", parsed.Text);

        using var geminiDoc = JsonDocument.Parse("""{"promptTokenCount": null, "code": "500", "ok": 42}""");
        Assert.Null(GeminiParser.Long(geminiDoc.RootElement, "promptTokenCount"));
        Assert.Null(GeminiParser.Long(geminiDoc.RootElement, "code"));
        Assert.Equal(42L, GeminiParser.Long(geminiDoc.RootElement, "ok"));
    }

    [Fact]
    public void OpenAIProvider_SupportsModeration_excludes_AzureSpeech()
    {
        var provider = new OpenAIProvider();
        Assert.True(provider.SupportsModeration(new ProviderOptions { Type = OpenAIProvider.OpenAIType }));
        Assert.False(provider.SupportsModeration(new ProviderOptions { Type = OpenAIProvider.AzureType }));
        Assert.False(provider.SupportsModeration(new ProviderOptions { Type = OpenAIProvider.AzureSpeechType }));
    }

    [Fact]
    public async Task ModelPricing_At_is_safe_under_concurrency_at_the_price_change_boundary()
    {
        var pricing = new ModelPricing
        {
            Currency = "USD",
            InputPerMillion = 2.0m,
            CachedInputPerMillion = 0.1m,
            OutputPerMillion = 10.0m,
            Changes =
            [
                new ModelPricing
                {
                    EffectiveFrom = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                    InputPerMillion = 4.0m,
                    CachedInputPerMillion = 0.2m,
                    OutputPerMillion = 20.0m,
                },
            ],
        };
        var before = new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero);
        var after = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            gate.Wait();
            for (var j = 0; j < 200; j++)
            {
                var pBefore = pricing.At(before);
                var pAfter = pricing.At(after);
                Assert.Equal(2.0m, pBefore.InputPerMillion);
                Assert.Equal(10.0m, pBefore.OutputPerMillion);
                Assert.Equal(4.0m, pAfter.InputPerMillion);
                Assert.Equal(20.0m, pAfter.OutputPerMillion);
            }
        }, Ct)).ToArray();
        gate.Set();
        await Task.WhenAll(tasks);

        // Replacing the Changes list with a new list of the same length invalidates the cache.
        pricing.Changes =
        [
            new ModelPricing
            {
                EffectiveFrom = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                InputPerMillion = 9.0m,
                CachedInputPerMillion = 0.5m,
                OutputPerMillion = 30.0m,
            },
        ];
        var updated = pricing.At(after);
        Assert.Equal(9.0m, updated.InputPerMillion);
        Assert.Equal(30.0m, updated.OutputPerMillion);
    }

    // ------------------------------------------------------------------ Helpers

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.UtcTicks;

        public DateTimeOffset UtcNow
        {
            get => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
            set => Volatile.Write(ref _ticks, value.UtcTicks);
        }

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class StubHttpFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(responder));

        private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                responder(request, cancellationToken);
        }
    }

    private sealed class StaticGoogleTokenSource : IGoogleAccessTokenSource
    {
        public ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken) =>
            ValueTask.FromResult("ya29.static-token");
    }

    private sealed class ChunkedStream(params byte[][] chunks) : Stream
    {
        private int _index;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            var chunk = chunks[_index++];
            chunk.CopyTo(buffer);
            return ValueTask.FromResult(chunk.Length);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Updates that come one after another keep the timer of the round from firing, so the time itself has to end the round.</summary>
    [Fact]
    public async Task Round_with_its_time_used_up_ends_although_updates_keep_coming()
    {
        var route = new ModelRoute("m1", "openai", "OpenAI", "gpt-6-luna", null, null, null, null, null, false, null);
        using var client = new RoundTimeoutChatClient(new SteadyChatClient(updates: 500, pauseMs: 20), TimeSpan.FromMilliseconds(200), route, "task");
        var received = 0;

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "test")], cancellationToken: Ct)) received++;
        });

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.InRange(received, 1, 499);
    }

    [Fact]
    public async Task Answer_that_ends_together_with_the_time_of_the_round_is_not_lost()
    {
        var route = new ModelRoute("m1", "openai", "OpenAI", "gpt-6-luna", null, null, null, null, null, false, null);
        using var client = new RoundTimeoutChatClient(new SteadyChatClient(updates: 1, pauseMs: 300), TimeSpan.FromMilliseconds(50), route, "task");

        Assert.Equal("x", (await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "test")], cancellationToken: Ct).ToChatResponseAsync(Ct)).Text);
    }

    /// <summary>A client that does not look at its token.</summary>
    private sealed class SteadyChatClient(int updates, int pauseMs) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (var i = 0; i < updates; i++)
            {
                await Task.Delay(pauseMs, CancellationToken.None);
                yield return new ChatResponseUpdate(ChatRole.Assistant, "x") { FinishReason = i == updates - 1 ? ChatFinishReason.Stop : null };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class DelayedHttp503ChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Simulates an HTTP 503 response with a status code and Retry-After that coincides with the end of the round timeout.
                throw new LlmException(LlmErrorKind.Unavailable, "HTTP 503", "openai", "gpt-6-luna", statusCode: 503, retryAfter: TimeSpan.FromSeconds(4));
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "unexpected"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubHedgedProvider(string secretUser) : IZiarnoProvider
    {
        public IReadOnlyCollection<string> Types { get; } = ["StubHedged"];

        public IChatClient CreateChatClient(ProviderContext context) => new StubHedgedClient(secretUser);
    }

    private sealed class StubHedgedClient(string secretUser) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (options?.ModelId == "fail-budget")
            {
                throw LlmBudget.Exceeded(
                    new BudgetRequest(new BudgetSubject("firma-a", secretUser), "hedged", "m1", 1m, "USD"),
                    BudgetCounter.UserDaily,
                    1m,
                    1m);
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (options?.ModelId == "fail-budget")
            {
                throw LlmBudget.Exceeded(
                    new BudgetRequest(new BudgetSubject("firma-a", secretUser), "hedged", "m1", 1m, "USD"),
                    BudgetCounter.UserDaily,
                    1m,
                    1m);
            }

            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok-stream");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CollectingLogger : ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception));
    }

    private sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }

    /// <summary>The copy that ends the call keeps every detail of the error, and the reported usage moves to it.</summary>
    [Fact]
    public void Error_without_recovery_keeps_the_details()
    {
        var error = new LlmException(LlmErrorKind.QuotaExhausted, "no funds", "p", "m", 402, "billing", TimeSpan.FromSeconds(3))
        {
            ModelAlias = "alias", ProviderMessage = "message", ProviderStatus = "status", ProviderReasons = ["reason"], IsProviderBillingFailure = true,
            ProviderGuardrail = "rule", ProviderGuardrailPhase = "pre_call", QuotaResetAt = DateTimeOffset.UnixEpoch,
            ContentFilter = new ContentFilterDetails([]), PendingOperationId = "zv1:x", IsAiSwitchPaused = true, IsLiteLlmDataClassRejected = true,
            Budget = new BudgetExceededDetails(new BudgetSubject("company"), null, 1m, 1m, "USD", 1m, "task", "alias"),
        };
        var usage = new UsageDetails { OutputTokenCount = 7 };
        error.Data["ziarno.chat.billed_usage"] = usage;

        var copy = error.WithoutRecovery();

        foreach (var property in typeof(LlmException).GetProperties()
            .Where(p => p.DeclaringType == typeof(LlmException) && p.Name is not (nameof(LlmException.ChatRecovery) or nameof(LlmException.IsTransient))))
        {
            Assert.NotNull(property.GetValue(error));
            Assert.Equal(property.GetValue(error), property.GetValue(copy));
        }

        Assert.Equal((ChatRecoveryMode.Stop, "no funds"), (copy.ChatRecovery, copy.Message));
        Assert.Same(error, copy.InnerException);
        Assert.Same(usage, copy.Data["ziarno.chat.billed_usage"]);
        Assert.Empty(error.Data);
        Assert.Equal("other", error.WithoutRecovery("other").Message);
    }
}

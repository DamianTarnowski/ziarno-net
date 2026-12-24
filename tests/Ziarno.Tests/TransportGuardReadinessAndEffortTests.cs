using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Speech;

namespace Ziarno.Tests;

/// <summary>
/// The guard of physical transport attempts before sending (<see cref="ModelTransportGuard"/>), the task readiness helpers with the
/// non-throwing <c>Try*Route</c> methods, and passing a raw <see cref="ZiarnoKeys.Effort"/> to Gemini and OpenAI/Azure Responses.
/// </summary>
public sealed class TransportGuardReadinessAndEffortTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---------------------------------------------------------------- ModelTransportGuard

    [Fact]
    public async Task ModelTransportGuard_Limit_blocks_before_SendAsync_without_retries_failover_or_opening_the_circuit_breaker()
    {
        var httpSends = 0;
        var handler = new CountingHandler(_ =>
        {
            Interlocked.Increment(ref httpSends);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":{"message":"overloaded","type":"server_error"}}""", Encoding.UTF8, "application/json"),
            };
        });

        var services = new ServiceCollection();
        services.AddHttpClient(ProviderContext.HttpClientNameFor("p1")).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddHttpClient(ProviderContext.HttpClientNameFor("p2")).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 3;
            o.Retry.BaseDelayMs = 1;
            o.Providers["p1"] = new() { Type = "OpenAI", Endpoint = "https://p1.invalid/v1", ApiKey = "k1" };
            o.Providers["p2"] = new() { Type = "OpenAI", Endpoint = "https://p2.invalid/v1", ApiKey = "k2" };
            o.Models["m1"] = new() { Provider = "p1", Model = "gpt-6-luna" };
            o.Models["m2"] = new() { Provider = "p2", Model = "gpt-6-luna" };
            o.Tasks["chat"] = new() { Model = "m1", Fallback = ["m2"] };
        }).AddOpenAI();

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // Limit(0): a hard block before the first send, so 0 HTTP calls, 0 retries, 0 failovers, and the model stays Healthy.
        using (var guard = ModelTransportGuard.Limit(0))
        using (var usage = UsageScope.Begin())
        {
            var ex = await Assert.ThrowsAsync<LlmException>(() =>
                ai.Chat("chat").GetResponseAsync("Hej", cancellationToken: Ct));
            Assert.Equal(LlmErrorKind.BudgetExceeded, ex.Kind);
            Assert.Equal(LlmException.TransportAttemptLimitCode, ex.ProviderCode);
            Assert.Equal(0, Volatile.Read(ref httpSends));
            Assert.Equal(0, guard.UsedAttempts);
            Assert.Equal(1, guard.BlockedAttempts);
            Assert.Equal(0, guard.RemainingAttempts);
            var record = Assert.Single(usage.Records);
            Assert.Equal(0, record.ModelTransportAttempts);
            Assert.Equal(LlmErrorKind.BudgetExceeded, record.Error);
            Assert.All(ai.ModelStatuses(), s => Assert.Equal(ModelState.Healthy, s.State));
        }

        // Limit(1): the first attempt is sent (503), the retry is blocked before the second send, so exactly 1 HTTP call in total.
        using (var guard = ModelTransportGuard.Limit(1))
        using (var usage = UsageScope.Begin())
        {
            var ex = await Assert.ThrowsAsync<LlmException>(() =>
                ai.Chat("chat").GetResponseAsync("Hej 2", cancellationToken: Ct));
            Assert.Equal(LlmErrorKind.BudgetExceeded, ex.Kind);
            Assert.Equal(LlmException.TransportAttemptLimitCode, ex.ProviderCode);
            Assert.Equal(1, Volatile.Read(ref httpSends));
            Assert.Equal(1, guard.UsedAttempts);
            Assert.Equal(1, guard.BlockedAttempts);
            Assert.Equal(0, guard.RemainingAttempts);
            var record = Assert.Single(usage.Records);
            Assert.Equal(1, record.ModelTransportAttempts);
        }
    }

    [Fact]
    public async Task ModelTransportGuard_blocks_within_an_embedding_batch_before_the_next_HTTP_request()
    {
        var capture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-api", "embed-batch.json"), Ct);
        var sends = 0;
        using var delivered = new ManualResetEventSlim();
        var handler = new CountingHandler(_ =>
        {
            if (Interlocked.Increment(ref sends) == 2) delivered.Set();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(capture, Encoding.UTF8, "application/json"),
            };
        });

        var services = new ServiceCollection();
        services.AddHttpClient(ProviderContext.HttpClientNameFor("gem")).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["gem"] = new() { Type = "GeminiApi", Endpoint = "https://gem.invalid/v1beta", ApiKey = "k" };
            o.Embeddings["default"] = new() { Provider = "gem", Model = "gemini-embedding-2", BatchSize = 1, Dimensions = 1536 };
        }).AddGoogle();

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // Refusing the third batch cancels the concurrent requests. The refusal is checked after two actual entries
        // into the transport, so the third attempt waits before its reservation. Only Limit decides about the limit.
        var attempts = 0;
        using var order = ModelTransportGuard.Use(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 3 && !delivered.Wait(TimeSpan.FromSeconds(10), Ct))
                throw new TimeoutException("The first two batches did not reach the transport.");
            return true;
        });
        using var guard = ModelTransportGuard.Limit(2);
        const string query = "Gdzie drzemie kot?";
        var options = new EmbeddingGenerationOptions { AdditionalProperties = new() { [ZiarnoKeys.EmbeddingTask] = ZiarnoKeys.EmbeddingQuery } };
        var ex = await Assert.ThrowsAsync<LlmException>(() =>
            ai.Embeddings().GenerateAsync([query, query, query], options, Ct));
        Assert.Equal(LlmErrorKind.BudgetExceeded, ex.Kind);
        Assert.Equal(LlmException.TransportAttemptLimitCode, ex.ProviderCode);
        Assert.Equal(2, Volatile.Read(ref sends));
        Assert.Equal(2, guard.UsedAttempts);
        Assert.Equal(1, guard.BlockedAttempts);
    }

    [Fact]
    public async Task ModelTransportGuard_nesting_rolls_back_the_reservation_and_Use_sanitizes_the_URI_and_is_safe_under_concurrency()
    {
        ModelTransportAttempt? captured = null;
        using var http = new HttpClient(new CountingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        // SanitizeUri removes user info, query and fragment before it passes the URI to the checking function.
        using (var custom = ModelTransportGuard.Use(attempt =>
        {
            captured = attempt;
            return true;
        }))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://user:secret@api.example.com/v1/chat?api-version=1&key=tajny#frag");
            using var resp = await ProviderHttp.SendAsync(http, req, TimeSpan.FromSeconds(5), "p", "m", Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(1, custom.UsedAttempts);
            Assert.Null(custom.MaxAttempts);
            Assert.Null(custom.RemainingAttempts);
        }

        Assert.NotNull(captured);
        Assert.Equal("p", captured.Value.Provider);
        Assert.Equal("m", captured.Value.Model);
        Assert.Equal("https://api.example.com/v1/chat", captured.Value.RequestUri?.AbsoluteUri);

        // Nesting: outer Limit(1), inner Limit(5): on the 2nd attempt the outer guard blocks and the inner one rolls back its reservation.
        using (var outer = ModelTransportGuard.Limit(1))
        using (var inner = ModelTransportGuard.Limit(5))
        {
            using var okReq = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/a");
            using var okResp = await ProviderHttp.SendAsync(http, okReq, TimeSpan.FromSeconds(5), "p", "m", Ct);
            Assert.Equal(1, outer.UsedAttempts);
            Assert.Equal(1, inner.UsedAttempts);

            using var blockedReq = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/b");
            await Assert.ThrowsAsync<LlmException>(() => ProviderHttp.SendAsync(http, blockedReq, TimeSpan.FromSeconds(5), "p", "m", Ct));
            Assert.Equal(1, outer.UsedAttempts);
            Assert.Equal(1, outer.BlockedAttempts);
            Assert.Equal(1, inner.UsedAttempts);
            Assert.Equal(0, inner.BlockedAttempts);
        }

        // An exception in the nested function rolls back the reservation of the outer scope.
        using (var outer = ModelTransportGuard.Limit(2))
        using (var throwing = ModelTransportGuard.Use(_ => throw new InvalidOperationException("boom")))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/c");
            await Assert.ThrowsAsync<InvalidOperationException>(() => ProviderHttp.SendAsync(http, req, TimeSpan.FromSeconds(5), "p", "m", Ct));
            Assert.Equal(0, outer.UsedAttempts);
            Assert.Equal(0, throwing.UsedAttempts);
        }

        // Concurrency: 32 parallel attempts against Limit(5) give exactly 5 admitted and 27 blocked.
        var parallelSends = 0;
        using var concurrentHttp = new HttpClient(new CountingHandler(_ =>
        {
            Interlocked.Increment(ref parallelSends);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using (var limit = ModelTransportGuard.Limit(5))
        {
            var tasks = Enumerable.Range(0, 32).Select(async i =>
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.example.com/r/{i}");
                    using var resp = await ProviderHttp.SendAsync(concurrentHttp, req, TimeSpan.FromSeconds(5), "p", "m", Ct);
                    return true;
                }
                catch (LlmException ex) when (ex.ProviderCode == LlmException.TransportAttemptLimitCode)
                {
                    return false;
                }
            });
            var results = await Task.WhenAll(tasks);
            Assert.Equal(5, results.Count(r => r));
            Assert.Equal(27, results.Count(r => !r));
            Assert.Equal(5, Volatile.Read(ref parallelSends));
            Assert.Equal(5, limit.UsedAttempts);
            Assert.Equal(27, limit.BlockedAttempts);
            Assert.Equal(0, limit.RemainingAttempts);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ModelTransportGuard.Limit(-1));
        Assert.Throws<ArgumentNullException>(() => ModelTransportGuard.Use(null!));
        Assert.Null(ModelTransportGuard.Current);
    }

    // ---------------------------------------------------------------- Readiness helpers and Try*Route

    [Fact]
    public void ZiarnoExtensions_TryRoute_and_IsConfigured_for_chat_speech_voice_and_images()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Providers["ok"] = new() { Type = "OpenAI", ApiKey = "k" };
            o.Providers["brak"] = new() { Type = "OpenAI" };
            o.Models["chat-ok"] = new() { Provider = "ok", Model = "gpt-6-luna" };
            o.Models["chat-brak"] = new() { Provider = "brak", Model = "gpt-6-luna" };
            o.Models["tts-ok"] = new() { Provider = "ok", Model = "gpt-4o-mini-tts" };
            o.Models["stt-brak"] = new() { Provider = "brak", Model = "gpt-transcribe" };
            o.Models["rt-ok"] = new() { Provider = "ok", Model = "gpt-realtime-2.1" };
            o.Models["img-brak"] = new() { Provider = "brak", Model = "gpt-image-1.5" };

            o.Tasks["czat-ok"] = new() { Model = "chat-brak", Fallback = ["chat-ok"] };
            o.Tasks["czat-brak"] = new() { Model = "chat-brak" };
            o.Speech.TextToSpeech["synteza"] = new() { Model = "tts-ok", Voice = "coral" };
            o.Speech.SpeechToText["transkrypcja"] = new() { Model = "stt-brak" };
            o.Realtime.Tasks["glos"] = new() { Model = "rt-ok" };
            o.Images.Tasks["obrazy"] = new() { Model = "img-brak" };
        }).AddOpenAI();

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // Chat: primary without a key and fallback with a key is ready; a task without any key is not ready; an unknown task is false, no exception.
        Assert.True(ai.IsTaskConfigured("CZAT-OK"));
        Assert.False(ai.IsTaskConfigured("czat-brak"));
        Assert.False(ai.IsTaskConfigured("nieznane"));

        // Speech: TTS and STT
        Assert.True(ai.TryTextToSpeechRoute("SYNTEZA", out var ttsRoute));
        Assert.Equal("synteza", ttsRoute.Task);
        Assert.True(ai.IsTextToSpeechConfigured("synteza"));
        Assert.False(ai.TryTextToSpeechRoute("brak", out _));
        Assert.False(ai.IsTextToSpeechConfigured("brak"));

        Assert.True(ai.TrySpeechToTextRoute("transkrypcja", out var sttRoute));
        Assert.Equal("transkrypcja", sttRoute.Task);
        Assert.False(ai.IsSpeechToTextConfigured("transkrypcja")); // no key
        Assert.False(ai.TrySpeechToTextRoute("brak", out _));

        // Realtime and images
        Assert.True(ai.TryRealtimeRoute("GLOS", out var rtRoute));
        Assert.Equal("glos", rtRoute.Task);
        Assert.True(ai.IsRealtimeConfigured("glos"));
        Assert.False(ai.TryRealtimeRoute("brak", out _));

        Assert.True(ai.TryImagesRoute("obrazy", out var imgRoute));
        Assert.Equal("obrazy", imgRoute.Task);
        Assert.False(ai.IsImagesConfigured("obrazy")); // no key
        Assert.False(ai.TryImagesRoute("brak", out _));
    }

    // ---------------------------------------------------------------- Raw ZiarnoKeys.Effort in Gemini and OpenAI/Azure

    [Fact]
    public void Raw_ZiarnoKeys_Effort_passes_to_Gemini_and_Responses_while_respecting_MinReasoning()
    {
        // Gemini: plain ReasoningEffort.None on gemini-3.8-flash gives the safe "low", but an explicit ZiarnoKeys.Effort = "minimal" is sent literally.
        var defaultNone = GeminiRequest.Thinking("gemini-3.8-flash", new ReasoningOptions { Effort = ReasoningEffort.None });
        Assert.Equal("low", (string?)defaultNone!["thinkingLevel"]);

        var rawMinimal = GeminiRequest.Thinking("gemini-3.8-flash", null, new AdditionalPropertiesDictionary { [ZiarnoKeys.Effort] = "minimal" });
        Assert.Equal("minimal", (string?)rawMinimal!["thinkingLevel"]);

        var rawXhigh = GeminiRequest.Thinking("gemini-4-carbon", new ReasoningOptions { Output = ReasoningOutput.Summary },
            new AdditionalPropertiesDictionary { [ZiarnoKeys.Effort] = "xhigh" });
        Assert.Equal("xhigh", (string?)rawXhigh!["thinkingLevel"]);
        Assert.True((bool)rawXhigh["includeThoughts"]!);

        // WithMaxEffort ("max") on Gemini is still safely clamped to high (Carbon) or xhigh (Hydrogen)
        var maxCarbon = GeminiRequest.Thinking("gemini-4-carbon", new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            new AdditionalPropertiesDictionary { [ZiarnoKeys.Effort] = "max" });
        Assert.Equal("high", (string?)maxCarbon!["thinkingLevel"]);
        var maxHydrogen = GeminiRequest.Thinking("gemini-4-hydrogen", new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh },
            new AdditionalPropertiesDictionary { [ZiarnoKeys.Effort] = "max" });
        Assert.Equal("xhigh", (string?)maxHydrogen!["thinkingLevel"]);

        // Gemini 2.x maps the raw level to thinkingBudget
        var gemini2Minimal = GeminiRequest.Thinking("gemini-2.5-flash", null, new AdditionalPropertiesDictionary { [ZiarnoKeys.Effort] = "minimal" });
        Assert.Equal(0, (int)gemini2Minimal!["thinkingBudget"]!);

        // OpenAI / Azure Responses: a raw ZiarnoKeys.Effort without options.Reasoning; GPT-6 gets "low" for "minimal", and "max" as it is.
        var settings = new OpenAISettings("openai", false, new Uri("https://api.openai.com/v1/"), "k", false, true, true,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        var minimalBody = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
        {
            ModelId = "gpt-6.1-sol",
            AdditionalProperties = new() { [ZiarnoKeys.Effort] = "minimal" },
        }, settings, stream: false);
        Assert.Equal("low", (string?)minimalBody["reasoning"]!["effort"]);

        var maxBody = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
        {
            ModelId = "gpt-6.1-sol",
            AdditionalProperties = new() { [ZiarnoKeys.Effort] = "max" },
        }, settings, stream: false);
        Assert.Equal("max", (string?)maxBody["reasoning"]!["effort"]);

        // ModelDefaultsChatClient: the floor MinReasoning = Low rejects a lower raw ZiarnoKeys.Effort = "minimal"
        var routeWithFloor = new ModelRoute("sol", "azure", "AzureOpenAI", "gpt-6.1-sol-eu", ReasoningEffort.Medium, ReasoningEffort.Low, null, null, null, false, null);
        var clamped = Pipeline.ModelDefaultsChatClient.Apply(new ChatOptions
        {
            AdditionalProperties = new() { [ZiarnoKeys.Effort] = "minimal" },
        }, routeWithFloor);
        Assert.False(clamped.AdditionalProperties?.ContainsKey(ZiarnoKeys.Effort) == true);
        Assert.Equal(ReasoningEffort.Low, clamped.Reasoning?.Effort);

        // Without MinReasoning a raw ZiarnoKeys.Effort = "minimal" passes through untouched
        var routeNoFloor = new ModelRoute("flash", "vertex", "Vertex", "gemini-3.8-flash", ReasoningEffort.Low, null, null, null, null, false, null);
        var preserved = Pipeline.ModelDefaultsChatClient.Apply(new ChatOptions
        {
            AdditionalProperties = new() { [ZiarnoKeys.Effort] = "minimal" },
        }, routeNoFloor);
        Assert.Equal("minimal", preserved.AdditionalProperties?[ZiarnoKeys.Effort]);

        // Anthropic Haiku 5: raw ZiarnoKeys.Effort = "max" on a route with Reasoning = None raises Reasoning.Effort, so thinking: disabled is not sent
        var anthropicSettings = new AnthropicSettings("anthropic", new Uri("https://api.anthropic.com/"), "k", "2026-10-21",
            false, false, false, 5, 5, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        var haikuNoneRoute = new ModelRoute("haiku", "anthropic", "Anthropic", "claude-haiku-5-5", ReasoningEffort.None, null, null, null, null, false, null);
        var haikuMax = Pipeline.ModelDefaultsChatClient.Apply(new ChatOptions
        {
            AdditionalProperties = new() { [ZiarnoKeys.Effort] = "max" },
        }, haikuNoneRoute);
        Assert.Equal(ReasoningEffort.ExtraHigh, haikuMax.Reasoning?.Effort);
        var haikuMaxBody = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "hi")], haikuMax, anthropicSettings, stream: false, useFallback: false);
        Assert.Null(haikuMaxBody["thinking"]);
        Assert.NotNull(haikuMaxBody["output_config"]?["effort"]);

        // The reverse: a route with Reasoning = High and raw ZiarnoKeys.Effort = "none" on Haiku 5 disables thinking
        var haikuHighRoute = new ModelRoute("haiku", "anthropic", "Anthropic", "claude-haiku-5-5", ReasoningEffort.High, null, null, null, null, false, null);
        var haikuOff = Pipeline.ModelDefaultsChatClient.Apply(new ChatOptions
        {
            AdditionalProperties = new() { [ZiarnoKeys.Effort] = "none" },
        }, haikuHighRoute);
        Assert.Equal(ReasoningEffort.None, haikuOff.Reasoning?.Effort);
        var haikuOffBody = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "hi")], haikuOff, anthropicSettings, stream: false, useFallback: false);
        Assert.Equal("disabled", (string?)haikuOffBody["thinking"]?["type"]);
    }

#pragma warning disable ZIARNO017
    [Fact]
    public async Task ModelTransportGuard_GoogleVideo_does_not_freeze_the_budget_or_fail_over()
    {
        var sends = 0;
        var handler = new CountingHandler(_ =>
        {
            Interlocked.Increment(ref sends);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"name":"operations/vid-1"}""", Encoding.UTF8, "application/json"),
            };
        });

        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1.00m));

        var services = new ServiceCollection();
        services.AddSingleton<ILlmBudget>(budget);
        services.AddHttpClient(ProviderContext.HttpClientNameFor("g1")).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddHttpClient(ProviderContext.HttpClientNameFor("g2")).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 2;
            o.Retry.BaseDelayMs = 1;
            o.Providers["g1"] = new() { Type = "GeminiApi", Endpoint = "https://g1.invalid/v1beta", ApiKey = "k1" };
            o.Providers["g2"] = new() { Type = "GeminiApi", Endpoint = "https://g2.invalid/v1beta", ApiKey = "k2" };
            o.Models["v1"] = new() { Provider = "g1", Model = "veo-3.1-lite-generate-001", Pricing = new() { VideoPerSecond = 0.05m } };
            o.Models["v2"] = new() { Provider = "g2", Model = "veo-3.1-lite-generate-001", Pricing = new() { VideoPerSecond = 0.05m } };
            o.Video.Tasks["wideo"] = new() { Model = "v1", Fallback = ["v2"] };
        }).AddGoogle();

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        using (LlmBudget.For(new BudgetSubject("t1")))
        using (var guard = ModelTransportGuard.Limit(0))
        {
            var ex = await Assert.ThrowsAsync<LlmException>(() => ai.Video("wideo").StartVideoAsync(
                new VideoGenerationRequest("krótki klip"),
                new VideoGenerationOptions { DurationSeconds = 4 },
                Ct));
            Assert.Equal(LlmErrorKind.BudgetExceeded, ex.Kind);
            Assert.Equal(LlmException.TransportAttemptLimitCode, ex.ProviderCode);
            Assert.DoesNotContain("may have started", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, Volatile.Read(ref sends));
            Assert.Equal(1, guard.BlockedAttempts);
        }

        // The budget reservation was settled to 0, so the full daily limit of 1.00 USD remains free.
        var fullReservation = await budget.ReserveAsync(new BudgetRequest(new BudgetSubject("t1"), "wideo", "v1", 1.00m, "USD"), Ct);
        await budget.SettleAsync(fullReservation, 0m, Ct);
    }
#pragma warning restore ZIARNO017

    [Fact]
    public async Task ModelTransportGuard_does_not_fail_over_in_Speech_Images_and_RealtimeBrowser()
    {
        var p1Sends = 0;
        var p2Sends = 0;
        var p1Handler = new CountingHandler(_ => { Interlocked.Increment(ref p1Sends); return new HttpResponseMessage(HttpStatusCode.OK); });
        var p2Handler = new CountingHandler(_ => { Interlocked.Increment(ref p2Sends); return new HttpResponseMessage(HttpStatusCode.OK); });

        var services = new ServiceCollection();
        services.AddHttpClient(ProviderContext.HttpClientNameFor("p1")).ConfigurePrimaryHttpMessageHandler(() => p1Handler);
        services.AddHttpClient(ProviderContext.HttpClientNameFor("p2")).ConfigurePrimaryHttpMessageHandler(() => p2Handler);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 1;
            o.Retry.BaseDelayMs = 1;
            o.Providers["p1"] = new() { Type = "OpenAI", Endpoint = "https://p1.invalid/v1", ApiKey = "k1" };
            o.Providers["p2"] = new() { Type = "OpenAI", Endpoint = "https://p2.invalid/v1", ApiKey = "k2" };
            o.Models["tts1"] = new() { Provider = "p1", Model = "gpt-4o-mini-tts" };
            o.Models["tts2"] = new() { Provider = "p2", Model = "gpt-4o-mini-tts" };
            o.Models["img1"] = new() { Provider = "p1", Model = "gpt-image-1.5" };
            o.Models["img2"] = new() { Provider = "p2", Model = "gpt-image-1.5" };
            o.Models["rt1"] = new() { Provider = "p1", Model = "gpt-realtime-2.1" };
            o.Models["rt2"] = new() { Provider = "p2", Model = "gpt-realtime-2.1" };
            o.Speech.TextToSpeech["tts"] = new() { Model = "tts1", Fallback = ["tts2"], Voice = "coral" };
            o.Images.Tasks["img"] = new() { Model = "img1", Fallback = ["img2"] };
            o.Realtime.Tasks["rt"] = new() { Model = "rt1", Fallback = ["rt2"] };
        }).AddOpenAI();

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // The predicate blocks only p1; p2 would be admitted if any layer failed over.
        using (ModelTransportGuard.Use(a => a.Provider != "p1"))
        {
            var ttsEx = await Assert.ThrowsAsync<LlmException>(() => ai.TextToSpeech("tts").GetAudioAsync("Cześć", cancellationToken: Ct));
            Assert.Equal(LlmException.TransportAttemptLimitCode, ttsEx.ProviderCode);

            var imgEx = await Assert.ThrowsAsync<LlmException>(() => ai.Images("img").GenerateAsync(new ImageGenerationRequest("kot"), cancellationToken: Ct));
            Assert.Equal(LlmException.TransportAttemptLimitCode, imgEx.ProviderCode);

            var rtEx = await Assert.ThrowsAsync<LlmException>(() => ai.RealtimeBrowser("rt").CreateClientSecretAsync(cancellationToken: Ct));
            Assert.Equal(LlmException.TransportAttemptLimitCode, rtEx.ProviderCode);
        }

        Assert.Equal(0, Volatile.Read(ref p1Sends));
        Assert.Equal(0, Volatile.Read(ref p2Sends));
    }

    [Fact]
    public async Task ModelTransportGuard_Anthropic_pause_turn_does_not_charge_for_the_blocked_segment()
    {
        var sends = 0;
        var handler = new CountingHandler(_ =>
        {
            Interlocked.Increment(ref sends);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "id": "msg_1",
                      "type": "message",
                      "role": "assistant",
                      "model": "claude-haiku-5-5",
                      "stop_reason": "pause_turn",
                      "content": [{"type": "text", "text": "część 1"}],
                      "usage": {"input_tokens": 120, "output_tokens": 25}
                    }
                    """, Encoding.UTF8, "application/json"),
            };
        });

        var services = new ServiceCollection();
        services.AddHttpClient(ProviderContext.HttpClientNameFor("ant")).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["ant"] = new() { Type = "Anthropic", Endpoint = "https://ant.invalid", ApiKey = "k" };
            o.Models["haiku"] = new() { Provider = "ant", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["chat"] = new() { Model = "haiku" };
        }).AddAnthropic();

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // Segment 1 returns pause_turn (120 input tokens, 25 output); segment 2 is blocked by Limit(1) and does NOT add an input estimate.
        using var guard = ModelTransportGuard.Limit(1);
        using var usage = UsageScope.Begin();
        var ex = await Assert.ThrowsAsync<LlmException>(() => ai.Chat("chat").GetResponseAsync("Długa wiadomość testowa do sprawdzenia rozliczenia segmentu.", cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.BudgetExceeded, ex.Kind);
        Assert.Equal(LlmException.TransportAttemptLimitCode, ex.ProviderCode);
        Assert.Equal(1, Volatile.Read(ref sends));
        var abandoned = Assert.Single(usage.Records, r => r.Operation == "abandoned");
        Assert.Equal(120, abandoned.InputTokens);
        Assert.Equal(25, abandoned.OutputTokens);
        Assert.Equal(UsageTokenSource.Provider, abandoned.TokenSource);
        Assert.Equal(0.000245m, abandoned.Cost);
        Assert.Equal(1, abandoned.ModelTransportAttempts);
    }

    [Fact]
    public async Task ModelTransportGuard_relative_URI_BaseAddress_cancelled_token_and_out_of_order_dispose()
    {
        ModelTransportAttempt? captured = null;
        using var httpWithBase = new HttpClient(new CountingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            BaseAddress = new Uri("https://user:secret@api.example.com/v1/"),
        };

        // Relative URI + BaseAddress: combined into an absolute URI and stripped of user info, query and fragment
        using (ModelTransportGuard.Use(a => { captured = a; return true; }))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("chat?api-key=tajny#frag", UriKind.Relative));
            using var resp = await ProviderHttp.SendAsync(httpWithBase, req, TimeSpan.FromSeconds(5), "p", "m", Ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        Assert.Equal("https://api.example.com/v1/chat", captured!.Value.RequestUri?.AbsoluteUri);

        // A relative URI without a BaseAddress also loses its ?query and #fragment
        var sanitizedRelative = ModelTransportGuard.SanitizeUri(new Uri("v1/chat?key=tajny#sekcja", UriKind.Relative));
        Assert.Equal("v1/chat", sanitizedRelative?.OriginalString);

        // An already cancelled CancellationToken throws OperationCanceledException before it reaches the guard
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        using (var guard = ModelTransportGuard.Limit(0))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/ok");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ProviderHttp.SendAsync(httpWithBase, req, TimeSpan.FromSeconds(5), "p", "m", cancelled.Token));
            Assert.Equal(0, guard.UsedAttempts);
            Assert.Equal(0, guard.BlockedAttempts);
        }

        // The predicate refuses BEFORE a slot is taken in the nested Limit(1)
        using (var outerPredicate = ModelTransportGuard.Use(_ => false))
        using (var innerLimit = ModelTransportGuard.Limit(1))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/ok");
            await Assert.ThrowsAsync<LlmException>(() => ProviderHttp.SendAsync(httpWithBase, req, TimeSpan.FromSeconds(5), "p", "m", Ct));
            Assert.Equal(1, outerPredicate.BlockedAttempts);
            Assert.Equal(0, innerLimit.UsedAttempts);
            Assert.Equal(0, innerLimit.BlockedAttempts);
        }

        // Out-of-order dispose: an outer scope closed before the inner one does not leave a closed scope in Current
        var outer = ModelTransportGuard.Limit(5);
        var inner = ModelTransportGuard.Limit(3);
        outer.Dispose();
        Assert.Same(inner, ModelTransportGuard.Current);
        inner.Dispose();
        Assert.Null(ModelTransportGuard.Current);
    }

    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Speech;
using Ziarno.Testing;
using Ziarno.Video;

#pragma warning disable ZIARNO019

namespace Ziarno.Tests;

/// <summary>
/// Speech, video, embeddings and costs in less usual conditions. Provider answers are recordings with the numbers or the sound replaced;
/// only the Veo answer of the Gemini API is built from its documentation, because that key has no free quota for video.
/// </summary>
public sealed class MediaAndCostEdgeCaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    // ------------------------------------------------------------ video

    private const string Operation = "models/veo-3.1-lite-generate-001/operations/abc123";

    private static string VeoDone(string uri) => new JsonObject
    {
        ["name"] = Operation,
        ["done"] = true,
        ["response"] = new JsonObject
        {
            ["generateVideoResponse"] = new JsonObject { ["generatedSamples"] = new JsonArray(new JsonObject { ["video"] = new JsonObject { ["uri"] = uri } }) },
        },
    }.ToJsonString();

    private static ServiceProvider VideoHost(string url, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["g"] = new() { Type = "GeminiApi", ApiKey = "test-key", Endpoint = url };
            o.Models["veo"] = new() { Provider = "g", Model = "veo-3.1-lite-generate-001" };
            o.Video.Tasks["clip"] = new() { Model = "veo", Resolution = "720p", DurationSeconds = 4 };
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static Task<VideoGenerationResult> GenerateAsync(ServiceProvider host) =>
        host.GetRequiredService<IZiarno>().Video("clip").GenerateVideoAsync(
            new VideoGenerationRequest("A river from above."), new VideoGenerationOptions { PollInterval = TimeSpan.FromMilliseconds(5) }, cancellationToken: Ct);

    [Fact]
    public async Task Veo_clip_of_the_Gemini_API_is_downloaded_with_the_key()
    {
        byte[] clip = [0, 0, 0, 24, .. "ftypmp42"u8, 0, 0, 0, 0, .. "mp42isom"u8];
        await using var upstream = new FaultyProvider(
            FaultyReply.Body($$"""{"name":"{{Operation}}"}"""),
            FaultyReply.Body(VeoDone("v1beta/files/clip-1:download?alt=media")),
            FaultyReply.Body(clip, "video/mp4"));
        await using var host = VideoHost(upstream.Url);

        var result = await GenerateAsync(host);

        Assert.Equal(clip, result.PrimaryVideo.Data.ToArray());
        Assert.Equal(3, upstream.Requests.Count);
        Assert.EndsWith("files/clip-1:download?alt=media", upstream.Requests[2].Path, StringComparison.Ordinal);
        Assert.All(upstream.Requests, r => Assert.Equal("test-key", r.Headers["x-goog-api-key"]));
        Assert.DoesNotContain("generateAudio", upstream.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Key_is_not_sent_to_an_address_outside_the_provider()
    {
        await using var stranger = new FaultyProvider(FaultyReply.Body("{}"));
        await using var upstream = new FaultyProvider(
            FaultyReply.Body($$"""{"name":"{{Operation}}"}"""), FaultyReply.Body(VeoDone(stranger.Url + "clip.mp4")), FaultyReply.Body($$"""{"name":"{{stranger.Url}}operations/1"}"""));
        await using var host = VideoHost(upstream.Url);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => GenerateAsync(host));
        Assert.Contains("outside the configured provider", error.ToString(), StringComparison.Ordinal);

        // The same for the identifier of the operation, which a handle kept outside the application could carry.
        error = await Assert.ThrowsAnyAsync<Exception>(() => GenerateAsync(host));
        Assert.Contains("outside the configured provider", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, stranger.Connections);
    }

    [Fact]
    public async Task Veo_clip_ready_in_the_answer_to_the_start_is_downloaded()
    {
        byte[] clip = [0, 0, 0, 24, .. "ftypmp42"u8, 0, 0, 0, 0, .. "mp42isom"u8];
        var done = VeoDone("v1beta/files/clip-1:download?alt=media");
        await using var upstream = new FaultyProvider(FaultyReply.Body(done), FaultyReply.Body(done), FaultyReply.Body(clip, "video/mp4"));
        await using var host = VideoHost(upstream.Url);

        Assert.Equal(clip, (await GenerateAsync(host)).PrimaryVideo.Data.ToArray());
    }

    [Theory]
    [InlineData("download/v1beta/files/clip-1:download?alt=media", true)]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/files/clip-1:download?alt=media", false)]
    public async Task Clip_comes_from_the_configured_server_only(string address, bool downloaded)
    {
        byte[] clip = [0, 0, 0, 24, .. "ftypmp42"u8, 0, 0, 0, 0, .. "mp42isom"u8];
        await using var upstream = new FaultyProvider(
            FaultyReply.Body($$"""{"name":"{{Operation}}"}"""),
            FaultyReply.Body(VeoDone("/" + address).Replace("/https:", "https:", StringComparison.Ordinal)),
            FaultyReply.Body(clip, "video/mp4"));
        await using var host = VideoHost(upstream.Url + "v1beta/");

        if (downloaded)
        {
            Assert.Equal(clip, (await GenerateAsync(host)).PrimaryVideo.Data.ToArray());
            Assert.Equal("/" + address, upstream.Requests[2].Path);
            return;
        }

        // A gateway has its own key, and Google is a stranger to it.
        var error = await Assert.ThrowsAnyAsync<Exception>(() => GenerateAsync(host));
        Assert.Contains("outside the configured provider", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_of_a_video_that_was_redirected_is_uncertain_and_not_repeated()
    {
        await using var upstream = new FaultyProvider(FaultyReply.Status(307, "{}"), FaultyReply.Body($$"""{"name":"{{Operation}}"}"""));
        await using var host = VideoHost(upstream.Url);

        await Assert.ThrowsAnyAsync<Exception>(() => GenerateAsync(host));

        Assert.Single(upstream.Requests);
    }

    /// <summary>Google hands the clip over to its storage: the key, and what a gateway adds to each request, stay with the provider.</summary>
    [Fact]
    public async Task Clip_from_the_storage_is_downloaded_without_any_key()
    {
        byte[] clip = [0, 0, 0, 24, .. "ftypmp42"u8, 0, 0, 0, 0, .. "mp42isom"u8];
        using var network = new Network(request => request.RequestUri!.Host == "storage.example.com"
            ? new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(clip) }
            : request.RequestUri.AbsolutePath.Contains("files", StringComparison.Ordinal) ? Redirect()
            : new(System.Net.HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Post ? $$"""{"name":"{{Operation}}"}""" : VeoDone("v1beta/files/clip-1:download?alt=media")) });
        await using var host = VideoHost("https://gateway.example.com/", s => s.AddHttpClient("ziarno-g", c => c.DefaultRequestHeaders.Add("X-Gateway-Key", "secret-1"))
            .ConfigurePrimaryHttpMessageHandler(() => network).AddHttpMessageHandler(() => new GatewayKey()));

        Assert.Equal(clip, (await GenerateAsync(host)).PrimaryVideo.Data.ToArray());

        var stored = Assert.Single(network.Requests, r => r.StartsWith("https://storage.example.com", StringComparison.Ordinal));
        Assert.DoesNotContain("secret", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", stored, StringComparison.Ordinal);
        Assert.All(network.Requests.Where(r => r != stored), r => Assert.Contains("secret-2", r, StringComparison.Ordinal));
    }

    /// <summary>With one connection allowed to the server, the clip would wait for the redirect that still holds it.</summary>
    [Fact]
    public async Task Redirect_releases_its_connection_before_the_clip_is_requested()
    {
        var redirect = Redirect();
        var body = new Body();
        redirect.Content = body;
        var releasedInTime = false;
        using var network = new Network(request =>
        {
            if (request.RequestUri!.Host == "storage.example.com")
            {
                releasedInTime = body.Released;
                return new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([0, 0, 0, 24, .. "ftypmp42"u8, 0, 0, 0, 0, .. "mp42isom"u8]) };
            }

            return request.RequestUri.AbsolutePath.Contains("files", StringComparison.Ordinal) ? redirect
                : new(System.Net.HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Post ? $$"""{"name":"{{Operation}}"}""" : VeoDone("v1beta/files/clip-1:download?alt=media")) };
        });
        await using var host = VideoHost("https://gateway.example.com/", s => s.AddHttpClient("ziarno-g").ConfigurePrimaryHttpMessageHandler(() => network));

        await GenerateAsync(host);

        Assert.True(releasedInTime);
    }

    private sealed class Body() : ByteArrayContent([1])
    {
        public bool Released { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Released = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Address_of_a_redirect_with_a_signature_does_not_reach_the_error_message()
    {
        using var network = new Network(_ => Redirect());
        await using var host = VideoHost("https://gateway.example.com/", s => s.AddHttpClient("ziarno-g").ConfigurePrimaryHttpMessageHandler(() => network));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => GenerateAsync(host));

        Assert.DoesNotContain("Signature", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("https://storage.example.com", error.ToString(), StringComparison.Ordinal);
        Assert.Single(network.Requests);
    }

    private static HttpResponseMessage Redirect() => new(System.Net.HttpStatusCode.Found)
    {
        Headers = { Location = new Uri("https://storage.example.com/clip.mp4?X-Goog-Signature=abc") },
        Content = new StringContent("<a href=\"https://storage.example.com/clip.mp4?X-Goog-Signature=abc\">Moved</a>"),
    };

    /// <summary>The servers on the way of a clip; an https address cannot be served by a local socket without a certificate.</summary>
    private sealed class Network(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri + "\n" + request.Headers);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class GatewayKey : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Add("X-Gateway-Key-2", "secret-2");
            return base.SendAsync(request, cancellationToken);
        }
    }

    // ------------------------------------------------------------ speech

    [Fact]
    public void Characters_that_XML_cannot_hold_do_not_break_the_SSML_document()
    {
        var ssml = AzureSpeechTextToSpeechClient.Ssml([new("pl-PL-ZofiaNeural", "Strona 1\f Koniec\u0002 \U0001F600", null)], "pl-PL", null);

        var spoken = System.Xml.Linq.XDocument.Parse(ssml).Root!.Value;
        Assert.Contains("Strona 1", spoken, StringComparison.Ordinal);
        Assert.EndsWith("\U0001F600", spoken, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Do zapłaty jest dokładnie 12 500 zł brutto.", 30, "12")]
    [InlineData("Kwota 1 250 000", 9, "1")]
    public void Shortened_text_does_not_end_inside_a_number(string text, int limit, string partOfNumber)
    {
        var spoken = SpeechText.ToSpeakable(text, new SpeechTextOptions { MaxChars = limit });

        Assert.DoesNotContain(partOfNumber, spoken, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Subtitles_have_gaps_only_where_a_pause_was_really_added(bool oneRequest)
    {
        // A dialog of two voices goes to Gemini in one request, and the provider sets the rhythm; three voices are read line by line and joined by Ziarno.
        var lines = oneRequest ? new[] { "Anna", "Jan" } : ["Anna", "Jan", "Ewa"];
        await using var upstream = new FaultyProvider([.. lines.Take(oneRequest ? 1 : 3).Select(_ => FaultyReply.Body(Sound(24_000)))]);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["g"] = new() { Type = "GeminiApi", ApiKey = "test-key", Endpoint = upstream.Url };
            o.Models["tts"] = new() { Provider = "g", Model = "gemini-3.8-flash-tts" };
            o.Speech.TextToSpeech["reader"] = new()
            {
                Model = "tts",
                PauseMs = 400,
                Voices = new(StringComparer.OrdinalIgnoreCase) { ["Anna"] = new() { ["tts"] = "Kore" }, ["Jan"] = new() { ["tts"] = "Puck" }, ["Ewa"] = new() { ["tts"] = "Leda" } },
            };
        }).AddGoogle();
        await using var host = services.BuildServiceProvider();

        var result = await host.GetRequiredService<IZiarno>().NarrateAsync("reader",
            new NarrationScript([new NarrationScene("s1", [.. lines.Select(name => new NarrationLine(name, "Dzień dobry."))])]),
            new NarrationOptions { SpeechOptions = oneRequest ? new ZiarnoTextToSpeechOptions { PauseMs = 400 } : null }, Ct);

        Assert.Equal(oneRequest ? 1 : 3, upstream.Connections);
        Assert.Equal(TimeSpan.FromMilliseconds(oneRequest ? 1000 : 3800), result.TotalDuration);
        for (var i = 1; i < result.Cues.Count; i++)
        {
            Assert.Equal(oneRequest ? 0 : 400, (result.Cues[i].Start - result.Cues[i - 1].End).TotalMilliseconds, 1.0);
        }
    }

    private static string Sound(int samples)
    {
        var node = JsonNode.Parse(Fixture("speech/gemini-tts-single.json"))!;
        node["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["data"] =
            Convert.ToBase64String(SpeechAudio.ToWav(new PcmAudio([.. Enumerable.Repeat((byte)4, samples * 2)], 24_000, 1)));
        return node.ToJsonString();
    }

    // ------------------------------------------------------------ usage and cost

    [Theory]
    [InlineData(200)]
    [InlineData(260)]   // the details may not add up to the total
    public void Audio_in_a_Gemini_prompt_is_counted_at_its_own_rate(int audioInDetails)
    {
        var json = $$"""
            {"promptTokenCount":1000,"candidatesTokenCount":10,"cachedContentTokenCount":200,"totalTokenCount":1010,
             "promptTokensDetails":[{"modality":"TEXT","tokenCount":100},{"modality":"AUDIO","tokenCount":900}],
             "cacheTokensDetails":[{"modality":"AUDIO","tokenCount":{{audioInDetails}}}]}
            """;
        using var usage = JsonDocument.Parse(json);

        foreach (var counted in new[] { GeminiParser.Usage(usage.RootElement), GeminiParser.ChatUsage(usage.RootElement) })
        {
            Assert.Equal(900, counted.InputAudioTokenCount);
            Assert.Equal(200, counted.AdditionalCounts![ZiarnoKeys.CachedAudioInputTokens]);
        }

        // The same in a stream that breaks after this part.
        var state = new GeminiStreamState("gemini", "gemini-3.8-flash");
        var part = "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"Dzień\"}]}}],\"usageMetadata\":" + json + "}";
        Assert.NotEmpty(state.Apply(part).ToList());
        Assert.Equal(900, state.Received!.InputAudioTokenCount);
        Assert.Equal(200, state.Received.AdditionalCounts![ZiarnoKeys.CachedAudioInputTokens]);
    }

    [Theory]
    [InlineData(""","is_byok":true,"cost_details":{"upstream_inference_cost":0.02}""", 21_000_000L)]
    [InlineData(""","is_byok":false,"cost_details":{"upstream_inference_cost":0.02}""", 1_000_000L)]
    [InlineData(""","is_byok":true""", null)]
    public void Cost_from_OpenRouter_with_an_own_key_includes_the_provider_price(string extra, long? nanos)
    {
        using var usage = JsonDocument.Parse($$"""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":0.001{{extra}}}""");

        var counted = ChatCompletionsParser.Usage(usage.RootElement);

        Assert.Equal(nanos, counted.AdditionalCounts?.TryGetValue(ZiarnoKeys.ProviderCostNanos, out var value) == true ? value : null);
    }

    [Theory]
    [InlineData(460_000, "0.4832121")]   // the turn has 470,675 input tokens, but its larger request only 456,020
    [InlineData(400_000, "0.9477871")]
    public async Task Long_context_price_applies_to_each_request_of_a_continued_turn(long threshold, string expected)
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body(Fixture("anthropic-pause-web-search.json")), FaultyReply.Body(ProviderUsageFixture.Read("anthropic-web-search.json")));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture", Settings = new() { ["WebSearchMaxUses"] = "12" } };
            o.Models["m"] = new()
            {
                Provider = "p",
                Model = "claude-haiku-5-5",
                Pricing = new()
                {
                    InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m,
                    LongContextThresholdTokens = threshold, LongContextInputPerMillion = 2m, LongContextOutputPerMillion = 10m,
                },
            };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();

        var response = await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("x", new ChatOptions { Tools = [new HostedWebSearchTool()] }, Ct);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), response.GetCost());
    }

    // ------------------------------------------------------------ payer

    private static (ServiceProvider Host, FaultyProvider Server) PayerHost(params FaultyReply[] replies)
    {
        var server = new FaultyProvider(replies);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "p", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddAnthropic();
        return (services.BuildServiceProvider(), server);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Payer_from_the_options_also_pays_for_the_calls_of_tools(bool streaming)
    {
        BudgetSubject? seen = null;
        var (host, server) = PayerHost(
            streaming ? FaultyReply.Stream(ProviderUsageFixture.Read("anthropic-thinking-tool.sse")) : FaultyReply.Body(ToolCall()), Answer(streaming));
        await using var _ = host;
        await using var __ = server;
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var payer = new BudgetSubject("tenant-1", "user-1");
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => { seen = LlmBudget.Subject; return "ok"; }, "otworz_skrzynke")] }.WithBudget(payer);

        if (streaming) await chat.GetStreamingResponseAsync("x", options, Ct).ToChatResponseAsync(Ct);
        else await chat.GetResponseAsync("x", options, Ct);

        Assert.Equal(payer, seen);
        Assert.Null(LlmBudget.Subject);
    }

    [Fact]
    public async Task Stream_returned_from_a_closed_payer_scope_keeps_its_payer()
    {
        var (host, server) = PayerHost(Answer(streaming: true));
        await using var _ = host;
        await using var __ = server;
        IAsyncEnumerable<ChatResponseUpdate> stream;
        using (LlmBudget.For(new("tenant-1", "user-1")))
        {
            stream = host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct);
        }

        using var usage = UsageScope.Begin();
        await stream.ToChatResponseAsync(Ct);

        var record = Assert.Single(usage.Records);
        Assert.Equal(("tenant-1", "user-1"), (record.Tenant, record.User));
    }

    private static string ToolCall() => """
        {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"tool_use","id":"toolu_1","name":"otworz_skrzynke","input":{}}],
         "stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5}}
        """;

    private static FaultyReply Answer(bool streaming) => streaming
        ? FaultyReply.Stream(string.Join("\n\n",
            """data: {"type":"message_start","message":{"id":"msg_2","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":10,"output_tokens":1}}}""",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"17 °C"}}""",
            """data: {"type":"content_block_stop","index":0}""",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}""",
            """data: {"type":"message_stop"}""") + "\n\n")
        : FaultyReply.Body("""{"id":"msg_2","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"text","text":"17 °C"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":5}}""");
}

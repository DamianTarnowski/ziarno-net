using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Providers;
using Ziarno.Speech;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Speech and image calls that the provider billed and that still ended with an error: the cost reaches the records and the budget. Speech
/// responses are the recordings from <c>Fixtures/speech</c> with the media type or the audio bytes replaced; the image provider is an object
/// that only passes on usage.
/// </summary>
public sealed class MediaAccountingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly BudgetSubject Payer = new("tenant-1", "user-1");

    // Three characters: Gemini records at most two in one request, so every line is a separate one.
    private static readonly SpeechTurn[] Dialog = [new("Anna", "Dzień dobry."), new("Jan", "Witam."), new("Ola", "Cześć.")];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Audio_that_cannot_be_read_after_it_was_billed_is_charged_and_the_error_names_the_model(bool streaming)
    {
        // A dialog fails on its second line; sentence streaming (a single text) on its first clip.
        FaultyReply[] replies = streaming
            ? [FaultyReply.Body(Speech("audio/mpeg"))]
            : [FaultyReply.Body(Speech("audio/wav")), FaultyReply.Body(Speech("audio/mpeg"))];
        await using var upstream = new FaultyProvider(replies);
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await using var host = SpeechHost(budget, upstream);
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        var tts = host.GetRequiredService<IZiarno>().TextToSpeech("voice");

        LlmException error;
        if (streaming)
        {
            error = await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var _ in tts.GetStreamingAudioAsync("Dzień dobry.", new ZiarnoTextToSpeechOptions { VoiceId = "Anna", StreamBySentence = true }, Ct))
                {
                }
            });
        }
        else
        {
            error = await Assert.ThrowsAsync<LlmException>(() => tts.GetDialogAudioAsync(Dialog, cancellationToken: Ct));
        }

        Assert.Contains("gemini-3.8-flash-tts", error.Message, StringComparison.Ordinal);
        Assert.Contains("audio/mpeg", error.Message, StringComparison.Ordinal);

        var record = Assert.Single(usage.Records);
        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, budget.Spent(Payer.Tenant).Today);
    }

    [Fact]
    public async Task Narrated_scene_includes_the_cost_of_a_model_that_failed_over()
    {
        await using var first = new FaultyProvider(FaultyReply.Body(Speech("audio/wav")), FaultyReply.ServerError());
        await using var second = new FaultyProvider(
            FaultyReply.Body(Speech("audio/wav")), FaultyReply.Body(Speech("audio/wav")), FaultyReply.Body(Speech("audio/wav")));
        await using var host = SpeechHost(null, first, second);
        using var usage = UsageScope.Begin();

        var result = await host.GetRequiredService<IZiarno>().NarrateAsync("voice", Script, cancellationToken: Ct);

        Assert.Equal(2, usage.Records.Count(r => r.Cost > 0m));
        Assert.Equal(usage.TotalCost, result.Cost);
        Assert.Equal(usage.TotalCost, result.Scenes[0].Cost);
    }

    [Fact]
    public async Task Narrated_scene_billed_in_two_currencies_is_an_error_that_keeps_the_scene()
    {
        await using var first = new FaultyProvider(FaultyReply.Body(Speech("audio/wav")), FaultyReply.ServerError());
        await using var second = new FaultyProvider(
            FaultyReply.Body(Speech("audio/wav")), FaultyReply.Body(Speech("audio/wav")), FaultyReply.Body(Speech("audio/wav")));
        await using var host = SpeechHost(null, o => o.Models["tts1"].Pricing!.Currency = "PLN", first, second);

        var error = await Assert.ThrowsAsync<NarrationException>(() =>
            host.GetRequiredService<IZiarno>().NarrateAsync("voice", Script, cancellationToken: Ct));

        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Single(error.CompletedScenes);
    }

    [Fact]
    public async Task Recording_is_not_read_without_a_required_payer()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new BudgetOptions { RequireSubject = true });
        services.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m)));
        services.AddZiarno(ConfigureTranscription).AddGoogle();
        await using var host = services.BuildServiceProvider();
        var stream = new CountingStream(length: null);

        await Assert.ThrowsAnyAsync<Exception>(() => host.GetRequiredService<IZiarno>().SpeechToText("notes").GetTextAsync(stream, cancellationToken: Ct));

        Assert.Equal(0, stream.BytesRead);
    }

    [Fact]
    public async Task Recording_with_a_known_length_over_the_limit_is_refused_before_reading()
    {
        var services = new ServiceCollection();
        services.AddZiarno(ConfigureTranscription).AddGoogle();
        await using var host = services.BuildServiceProvider();
        var stream = new CountingStream(length: 1L << 40);

        await Assert.ThrowsAsync<ArgumentException>(() => host.GetRequiredService<IZiarno>().SpeechToText("notes").GetTextAsync(stream, cancellationToken: Ct));

        Assert.Equal(0, stream.BytesRead);
    }

    [Fact]
    public async Task Recording_without_a_known_length_is_read_only_up_to_the_limit()
    {
        var options = new ZiarnoOptions();
        ConfigureTranscription(options);
        var route = new SpeechToTextTaskRoute(
            "notes", [new SpeechModelRoute("stt", "g", "GeminiApi", "gemini-3.5-transcribe", null, null, false)], options.Speech.SpeechToText["notes"]);
        var runner = new SpeechRunner(
            "notes", "speech-to-text", new ModelHealth(options.Failover, TimeProvider.System), reporter: null!, options.Retry, budget: null,
            defaultPayer: null, requirePayer: false, telemetry: false, TimeProvider.System, NullLogger.Instance);
        using var client = new ZiarnoSpeechToTextClient(
            route, _ => throw new InvalidOperationException("The provider must not be called."), runner, TimeProvider.System, maxAudioBytes: 1_000_000);
        var stream = new CountingStream(length: null);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetTextAsync(stream, cancellationToken: Ct));

        Assert.InRange(stream.BytesRead, 1_000_001, 1_200_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Image_attempt_billed_without_an_image_is_charged(bool usageOnTheError)
    {
        var provider = new BilledImageProvider(usageOnTheError);
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var services = new ServiceCollection();
        services.AddSingleton<IZiarnoProvider>(provider);
        services.AddSingleton<ILlmBudget>(budget);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["fake"] = new() { Type = BilledImageProvider.Type, ApiKey = "k" };
            o.Models["img"] = new() { Provider = "fake", Model = "image-model", Pricing = new ModelPricing { OutputPerMillion = 10m } };
            o.Images.Tasks["picture"] = new() { Model = "img" };
        });
        await using var host = services.BuildServiceProvider();
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();

        await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().Images("picture").GenerateAsync(new ImageGenerationRequest("A lighthouse."), cancellationToken: Ct));

        Assert.Equal(0.01m, Assert.Single(usage.Records).Cost);
        Assert.Equal(0.01m, budget.Spent(Payer.Tenant).Today);
    }

    /// <summary>A long text goes to the provider in parts. Whatever stops the second part, the first one is paid for.</summary>
    [Theory]
    [InlineData("gpt-4o-mini-tts", "error")]
    [InlineData("gpt-4o-mini-tts", "unreadable")]
    [InlineData("gpt-4o-mini-tts", "cancelled")]
    [InlineData("tts-1", "error")]
    [InlineData("tts-1", "cancelled")]
    [InlineData("azure", "error")]
    [InlineData("azure", "cancelled")]
    public async Task Long_text_that_fails_in_a_later_part_is_charged_for_the_earlier_ones(string model, string failure)
    {
        var tokens = model == "gpt-4o-mini-tts";
        var recorded = tokens ? FaultyReply.Body(OpenAISpeech(), "text/event-stream") : FaultyReply.Body(new byte[4_800], "audio/pcm");
        await using var upstream = new FaultyProvider(recorded, failure switch
        {
            "error" => FaultyReply.ServerError(),
            "unreadable" => FaultyReply.Body(OpenAISpeech(unreadable: true), "text/event-stream"),
            _ => FaultyReply.Silent(),
        });
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await using var host = LongTextHost(budget, upstream, model);
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var synthesis = host.GetRequiredService<IZiarno>().TextToSpeech("long").GetAudioAsync(LongText, cancellationToken: cancel.Token);
        if (failure == "cancelled")
        {
            await upstream.WaitForRequestsAsync(2, TimeSpan.FromSeconds(30), Ct);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => synthesis);
        }
        else
        {
            await Assert.ThrowsAsync<LlmException>(() => synthesis);
        }

        var record = Assert.Single(usage.Records);
        if (tokens)
        {
            var parts = failure == "unreadable" ? 2 : 1;                   // the unreadable part reported its usage as well
            Assert.Equal((6L * parts, 47L * parts), (record.InputTokens, record.OutputTokens));
        }
        else
        {
            Assert.InRange(record.Characters, 1, LongText.Length - 1);
        }

        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, budget.Spent(Payer.Tenant).Today);
    }

    [Fact]
    public async Task Unexpected_errors_later_in_a_sentence_stream_are_recorded_as_failures()
    {
        await using var upstream = new FaultyProvider(FaultyReply.Body(OpenAISpeech(), "text/event-stream"));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await using var host = LongTextHost(budget, upstream, "gpt-4o-mini-tts", failSecondChunk: true);
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        var voice = host.GetRequiredService<IZiarno>().TextToSpeech("long");
        var options = new ZiarnoTextToSpeechOptions { StreamBySentence = true, FirstChunkMaxChars = 30, SubsequentChunkMaxChars = 60 };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in voice.GetStreamingAudioAsync("This is the first sentence. This is the second sentence.", options, Ct))
            {
            }
        });

        Assert.Equal("The second request was interrupted.", error.Message);
        Assert.Single(upstream.Bodies);
        var record = Assert.Single(usage.Records);
        Assert.Equal(LlmErrorKind.Unknown, record.Error);
        Assert.Equal(47, record.OutputTokens);
        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, budget.Spent(Payer.Tenant).Today);
    }

    private sealed class InterruptSecondRequest : DelegatingHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 2
                ? throw new InvalidOperationException("The second request was interrupted.")
                : base.SendAsync(request, cancellationToken);
    }

    [Fact]
    public async Task Parts_of_a_repeated_synthesis_are_all_charged()
    {
        var part = FaultyReply.Body(OpenAISpeech(), "text/event-stream");
        await using var upstream = new FaultyProvider(part, FaultyReply.ServerError(), part, part);
        await using var host = LongTextHost(null, upstream, "gpt-4o-mini-tts", o =>
        {
            o.Retry.MaxRetries = 1;
            o.Retry.BaseDelayMs = 1;
        });
        using var usage = UsageScope.Begin();

        await host.GetRequiredService<IZiarno>().TextToSpeech("long").GetAudioAsync(LongText, cancellationToken: Ct);

        Assert.Equal(3 * 47, Assert.Single(usage.Records).OutputTokens);
    }

    [Fact]
    public async Task Synthesis_stream_without_usage_reports_the_unreadable_audio_and_no_usage()
    {
        var events = Events(OpenAISpeech(unreadable: true)).Where(e => !e.Contains("speech.audio.done", StringComparison.Ordinal));

        var error = await Assert.ThrowsAsync<LlmException>(() => OpenAITextToSpeechClient.ParseStreamAsync(events.ToAsyncEnumerable(), "openai", "m"));

        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Contains("corrupted audio", error.Message, StringComparison.Ordinal);
        Assert.Null(error.Data["ziarno.chat.billed_usage"]);
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"message":"server error","type":"server_error"}}""")]
    [InlineData("""{"type":""")]
    public async Task Synthesis_stream_that_fails_after_its_usage_carries_the_usage(string last)
    {
        var events = Events(OpenAISpeech()).Append(last);

        var error = await Assert.ThrowsAsync<LlmException>(() => OpenAITextToSpeechClient.ParseStreamAsync(events.ToAsyncEnumerable(), "openai", "m"));

        Assert.Equal(47, Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount);
    }

    /// <summary>The recorded image responses with their usage and the content changed.</summary>
    [Theory]
    [InlineData("openai", "empty")]
    [InlineData("openai", "unreadable")]
    [InlineData("gemini", "empty")]
    [InlineData("gemini", "unreadable")]
    [InlineData("gemini", "no candidate")]
    [InlineData("gemini", "blocked")]
    [InlineData("gemini", "another shape")]
    public async Task Image_response_without_a_readable_image_is_charged_for_its_reported_usage(string provider, string content)
    {
        var openai = provider == "openai";
        await using var upstream = new FaultyProvider(FaultyReply.Body(ImageResponse(openai, content).ToJsonString()));
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await using var host = ImageHost(budget, upstream, openai);
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            host.GetRequiredService<IZiarno>().Images("picture").GenerateAsync(new ImageGenerationRequest("A lighthouse."), cancellationToken: Ct));

        var record = Assert.Single(usage.Records);
        Assert.Equal(openai ? (24L, 196L) : (18L, 1120L), (record.InputTokens, record.OutputTokens));
        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, budget.Spent(Payer.Tenant).Today);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Image_response_may_omit_the_usage(bool openai)
    {
        var response = ImageResponse(openai, "as recorded");
        response[openai ? "usage" : "usageMetadata"] = null;
        await using var upstream = new FaultyProvider(FaultyReply.Body(response.ToJsonString()));
        await using var host = ImageHost(null, upstream, openai);

        var result = await host.GetRequiredService<IZiarno>().Images("picture").GenerateAsync(new ImageGenerationRequest("A lighthouse."), cancellationToken: Ct);

        Assert.Single(result.Contents.OfType<DataContent>());
    }

    private static readonly string LongText = string.Concat(Enumerable.Repeat("This is a sentence of the text. ", 200));

    private static string OpenAISpeech(bool unreadable = false)
    {
        var recorded = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", "openai-tts-sse.txt"));
        return unreadable ? recorded.Replace("\"audio\":\"", "\"audio\":\"%", StringComparison.Ordinal) : recorded;
    }

    private static IEnumerable<string> Events(string stream) =>
        stream.Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => l[6..].Trim());

    private static JsonNode ImageResponse(bool openai, string content)
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Fixtures", "images", openai ? "openai-generation-gpt-image-2.json" : "gemini-generation-lite.json")))!;
        switch (content)
        {
            case "empty" when openai:
                node["data"] = new JsonArray();
                break;
            case "unreadable" when openai:
                node["data"]![0]!["b64_json"] = "%%%";
                break;
            case "empty":
                node["candidates"]![0]!["content"]!["parts"] = new JsonArray();
                break;
            case "unreadable":
                node["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["data"] = "%%%";
                break;
            case "no candidate":
                node["candidates"] = new JsonArray();
                break;
            case "blocked":
                node.AsObject().Remove("candidates");
                node["promptFeedback"] = new JsonObject { ["blockReason"] = "SAFETY" };
                break;
            case "another shape":
                node["candidates"]![0]!["content"] = "text";
                break;
        }

        return node;
    }

    private static ServiceProvider ImageHost(ILlmBudget? budget, FaultyProvider upstream, bool openai)
    {
        var services = new ServiceCollection();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new()
            {
                Type = openai ? OpenAIProvider.OpenAIType : GoogleProvider.GeminiApiType,
                ApiKey = "test-key",
                Endpoint = openai ? upstream.Url + "v1" : upstream.Url,
            };
            o.Models["img"] = new()
            {
                Provider = "p",
                Model = openai ? "gpt-image-2" : "gemini-3.1-flash-lite-image",
                Pricing = new ModelPricing { InputPerMillion = 5m, OutputPerMillion = 10m, ImageOutputPerMillion = 40m },
            };
            o.Images.Tasks["picture"] = new() { Model = "img" };
        }).AddGoogle().AddOpenAI();
        return services.BuildServiceProvider();
    }

    /// <summary>Task <c>long</c> with one OpenAI or Azure Speech model that takes <see cref="LongText"/> in two parts.</summary>
    private static ServiceProvider LongTextHost(ILlmBudget? budget, FaultyProvider upstream, string model, Action<ZiarnoOptions>? configure = null, bool failSecondChunk = false)
    {
        var services = new ServiceCollection();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        var azure = model == "azure";
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["p"] = new()
            {
                Type = azure ? OpenAIProvider.AzureSpeechType : OpenAIProvider.OpenAIType,
                ApiKey = "test-key",
                Endpoint = azure ? upstream.Url : upstream.Url + "v1",
            };
            if (azure)
            {
                o.Providers["p"].Settings["SsmlMaxChars"] = "4000";
            }

            o.Models["tts"] = new()
            {
                Provider = "p",
                Model = model,
                Pricing = model == "gpt-4o-mini-tts"
                    ? new ModelPricing { InputPerMillion = 0.6m, OutputPerMillion = 12m, AudioOutputPerMillion = 12m }
                    : new ModelPricing { CharactersPerMillion = 15m },
            };
            o.Speech.TextToSpeech["long"] = new() { Model = "tts", Voice = azure ? "en-US-AvaNeural" : "coral", Language = "en-US" };
            configure?.Invoke(o);
        }).AddOpenAI();
        if (failSecondChunk)
            services.AddHttpClient(ProviderContext.HttpClientNameFor("p")).AddHttpMessageHandler(() => new InterruptSecondRequest());
        return services.BuildServiceProvider();
    }

    private static NarrationScript Script => new([new NarrationScene("scene-1", [.. Dialog.Select(t => new NarrationLine(t.Speaker!, t.Text))], "Start")]);

    private static string Speech(string mediaType)
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", "gemini-tts-single.json")))!;
        var inline = node["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!;
        inline["mimeType"] = mediaType;
        inline["data"] = Convert.ToBase64String(
            mediaType == "audio/wav" ? SpeechAudio.ToWav(new PcmAudio(new byte[4_800], 24_000)) : Encoding.ASCII.GetBytes("ID3 not a PCM recording"));
        return node.ToJsonString();
    }

    private static ServiceProvider SpeechHost(ILlmBudget? budget, params FaultyProvider[] upstreams) => SpeechHost(budget, _ => { }, upstreams);

    /// <summary>Task <c>voice</c> with models <c>tts1</c>, <c>tts2</c>… in failover order, each on its own server.</summary>
    private static ServiceProvider SpeechHost(ILlmBudget? budget, Action<ZiarnoOptions> configure, params FaultyProvider[] upstreams)
    {
        var services = new ServiceCollection();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            var aliases = upstreams.Select((_, i) => $"tts{i + 1}").ToList();
            foreach (var (alias, upstream) in aliases.Zip(upstreams))
            {
                o.Providers[alias] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "test-key", Endpoint = upstream.Url };
                o.Models[alias] = new()
                {
                    Provider = alias,
                    Model = "gemini-3.8-flash-tts",
                    Pricing = new ModelPricing { InputPerMillion = 0.5m, OutputPerMillion = 9m, AudioOutputPerMillion = 9m },
                };
            }

            Dictionary<string, string> Voice(string name) => aliases.ToDictionary(a => a, _ => name);
            o.Speech.TextToSpeech["voice"] = new()
            {
                Model = aliases[0],
                Fallback = [.. aliases.Skip(1)],
                Voices = new() { ["Anna"] = Voice("Kore"), ["Jan"] = Voice("Puck"), ["Ola"] = Voice("Leda") },
            };
            configure(o);
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static void ConfigureTranscription(ZiarnoOptions o)
    {
        o.Providers["g"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "test-key", Endpoint = "http://127.0.0.1:9/" };
        o.Models["stt"] = new() { Provider = "g", Model = "gemini-3.5-transcribe", Pricing = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 1m } };
        o.Speech.SpeechToText["notes"] = new() { Model = "stt" };
    }

    /// <summary>Endless zeros; seekable only when it declares a length.</summary>
    private sealed class CountingStream(long? length) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => length is not null;

        public override bool CanWrite => false;

        public override long Length => length ?? throw new NotSupportedException();

        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            BytesRead += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BilledImageProvider(bool usageOnTheError) : IZiarnoProvider, IImageGenerator
    {
        public const string Type = "BilledImage";

        IReadOnlyCollection<string> IZiarnoProvider.Types => [Type];

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();

        public ImageCapabilities? ImageCapabilities(ProviderOptions options) => new(["png"]);

        public IImageGenerator CreateImageGenerator(ProviderContext context) => this;

        public Task<ImageGenerationResponse> GenerateAsync(
            ImageGenerationRequest request, ImageGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = 1000 };
            if (!usageOnTheError)
            {
                return Task.FromResult(new ImageGenerationResponse([]) { Usage = usage });
            }

            var error = new LlmException(LlmErrorKind.ContentFiltered, "blocked", "fake", "image-model");
            error.Data["ziarno.chat.billed_usage"] = usage;   // BilledUsage is linked into several assemblies, so its name is ambiguous here
            throw error;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

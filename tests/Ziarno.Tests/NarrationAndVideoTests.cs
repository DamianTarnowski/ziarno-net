using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Unit tests of the multi-scene narrator <see cref="Narration"/> and the video generator <see cref="IZiarnoVideoGenerator"/>.
/// They use only real recordings from <c>Fixtures/speech</c> and <c>Fixtures/video</c>, served by <see cref="FaultyProvider"/>.
/// </summary>
public sealed class NarrationAndVideoTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MinimalMp4Bytes = "\0\0\0\x18ftypmp42\0\0\0\0mp42isom"u8.ToArray();

    [Fact]
    public void VideoCapabilities_keeps_the_earlier_constructor_and_deconstruction()
    {
        IReadOnlyCollection<string> resolutions = ["720p"];
        IReadOnlyCollection<string> ratios = ["16:9"];
        var legacy = typeof(VideoCapabilities).GetConstructor([typeof(IReadOnlyCollection<string>), typeof(IReadOnlyCollection<string>),
            typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(bool)]);
        Assert.NotNull(legacy);
        var previous = Assert.IsType<VideoCapabilities>(legacy.Invoke([resolutions, ratios, 4, 8, 2, true, false, true]));
        Assert.Equal(previous, new VideoCapabilities(resolutions, ratios, 4, 8, 2, true, false, true));
        Assert.False(previous.BilledByTokens);

        var current = previous with { BilledByTokens = true };
        var (actualResolutions, actualRatios, min, max, count, startImage, audio, negative) = current;
        Assert.Equal((resolutions, ratios, 4, 8, 2, true, false, true),
            (actualResolutions, actualRatios, min, max, count, startImage, audio, negative));

        var defaults = new VideoCapabilities(resolutions, ratios, 4, 8, 2, BilledByTokens: true);
        var (_, _, _, _, _, defaultStartImage, defaultAudio, defaultNegative, billedByTokens) = defaults;
        Assert.Equal((true, true, true, true), (defaultStartImage, defaultAudio, defaultNegative, billedByTokens));
    }

    [Theory]
    [InlineData("{\"Resolutions\":[\"720p\"],\"AspectRatios\":[\"16:9\"],\"MaxDurationSeconds\":8}", false)]
    [InlineData("{\"Resolutions\":[\"720p\"],\"AspectRatios\":[\"16:9\"],\"MaxDurationSeconds\":8,\"BilledByTokens\":true}", true)]
    public void VideoCapabilities_JSON_supports_the_earlier_and_the_new_format(string json, bool billedByTokens)
    {
        var capabilities = JsonSerializer.Deserialize<VideoCapabilities>(json);
        Assert.NotNull(capabilities);
        Assert.Equal(["720p"], capabilities.Resolutions);
        Assert.Equal(["16:9"], capabilities.AspectRatios);
        Assert.Equal(8, capabilities.MaxDurationSeconds);
        Assert.Equal(1, capabilities.MinDurationSeconds);
        Assert.Equal(1, capabilities.MaxVideosPerRequest);
        Assert.True(capabilities.StartImage);
        Assert.True(capabilities.Audio);
        Assert.True(capabilities.NegativePrompt);
        Assert.Equal(billedByTokens, capabilities.BilledByTokens);
    }

    private static string SpeechFixtureWithPcmSamples(string fileName, int sampleCount, short sampleValue)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", fileName);
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        var pcm = new byte[sampleCount * 2];
        for (var i = 0; i < sampleCount; i++)
        {
            pcm[i * 2] = (byte)(sampleValue & 0xFF);
            pcm[(i * 2) + 1] = (byte)((sampleValue >> 8) & 0xFF);
        }

        var wav = SpeechAudio.ToWav(new PcmAudio(pcm, 24_000, 1));
        node["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["data"] = Convert.ToBase64String(wav);
        return node.ToJsonString();
    }

    private static string VideoFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", fileName);
        var raw = File.ReadAllText(path);
        var mp4Base64 = Convert.ToBase64String(MinimalMp4Bytes);
        return raw
            .Replace("<3412404 znaków base64 — usunięte z nagrania>", mp4Base64, StringComparison.Ordinal)
            .Replace("<2820324 znaków base64 — usunięte z nagrania>", mp4Base64, StringComparison.Ordinal)
            .Replace("<11334740 znaków base64 — usunięte z nagrania>", mp4Base64, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Narration_assembles_WAV_scenes_with_an_exact_timeline_silence_WebVTT_and_chapters()
    {
        // Scene 1: 24,000 samples @ 24 kHz = exactly 1.000 s. Scene 2: 12,000 samples @ 24 kHz = exactly 0.500 s.
        var scene1Json = SpeechFixtureWithPcmSamples("gemini-tts-dialog.json", 24_000, 1000);
        var scene2Json = SpeechFixtureWithPcmSamples("gemini-tts-single.json", 12_000, 2000);

        await using var upstream = new FaultyProvider(
            FaultyReply.Body(scene1Json),
            FaultyReply.Body(scene2Json));

        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["g"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = upstream.Url };
            o.Models["tts"] = new ModelOptions
            {
                Provider = "g",
                Model = "gemini-3.8-flash-tts",
                Pricing = new ModelPricing { InputPerMillion = 0.50m, OutputPerMillion = 9.00m, AudioOutputPerMillion = 9.00m },
            };
            o.Tasks["default"] = new TaskOptions { Model = "tts" };
            o.Speech.TextToSpeech["lektor"] = new TextToSpeechTaskOptions
            {
                Model = "tts",
                Voices = new Dictionary<string, Dictionary<string, string>>
                {
                    ["Nauczyciel"] = new() { ["tts"] = "Kore" },
                    ["Uczen"] = new() { ["tts"] = "Puck" },
                },
            };
        }).AddGoogle();

        await using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        var script = new NarrationScript(
        [
            new NarrationScene(
                "scena-1",
                [
                    new NarrationLine("Nauczyciel", "Spójrzmy na wzór a < b & c."),
                    new NarrationLine("Uczen", "Rozumiem!"),
                ],
                Title: "Wprowadzenie"),
            new NarrationScene(
                "scena-2",
                [
                    new NarrationLine("Nauczyciel", "Podsumujmy wyniki doświadczenia."),
                ],
                Title: "Podsumowanie"),
        ]);

        var result = await ai.NarrateAsync(
            "lektor",
            script,
            new NarrationOptions { DefaultScenePause = TimeSpan.FromMilliseconds(250) },
            Ct);

        Assert.Equal(2, upstream.Connections);
        Assert.Equal(24_000, result.SampleRate);
        Assert.Equal(1, result.Channels);
        Assert.Equal(TimeSpan.FromMilliseconds(1_750), result.TotalDuration);

        // Sample check: 24,000 (scene 1) + 6,000 (250 ms of silence) + 12,000 (scene 2) = 42,000 samples = 84,000 bytes of PCM.
        var wav = SpeechAudio.ReadWav(result.WavBytes);
        Assert.Equal(84_000, wav.Data.Length);
        for (var b = 48_000; b < 60_000; b++)
        {
            Assert.Equal(0, wav.Data[b]); // silence between scene 1 and scene 2
        }

        Assert.Equal(2, result.Scenes.Count);
        Assert.Equal(TimeSpan.Zero, result.Scenes[0].Start);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Scenes[0].End);
        Assert.Equal(TimeSpan.FromMilliseconds(1_250), result.Scenes[1].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(1_750), result.Scenes[1].End);

        Assert.Equal(3, result.Cues.Count);
        Assert.True(result.Cues[0].End > TimeSpan.FromMilliseconds(600)); // a longer line gets proportionally more time
        Assert.Equal(result.Scenes[0].End, result.Cues[1].End);
        Assert.True(result.Cost > 0m);
        Assert.Equal("USD", result.Currency);

        var vtt = result.ToWebVtt();
        Assert.StartsWith("WEBVTT\n\n", vtt, StringComparison.Ordinal);
        Assert.Contains("NOTE scene:scena-1 — Wprowadzenie", vtt, StringComparison.Ordinal);
        Assert.Contains("<v Nauczyciel>Spójrzmy na wzór a &lt; b &amp; c.", vtt, StringComparison.Ordinal);
        Assert.Contains("00:00:01.250 --> 00:00:01.750", vtt, StringComparison.Ordinal);

        var chapters = result.ToChaptersWebVtt();
        Assert.Contains("00:00:00.000 --> 00:00:01.000\nWprowadzenie", chapters, StringComparison.Ordinal);
        Assert.Contains("00:00:01.250 --> 00:00:01.750\nPodsumowanie", chapters, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Video_Omni_and_Veo_calculate_token_and_per_second_cost_and_set_AiGenerated()
    {
        await using var upstream = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-2-in-progress.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")),
            FaultyReply.Body(VideoFixture("veo-1-start.json")),
            FaultyReply.Body(VideoFixture("veo-2-in-progress.json")),
            FaultyReply.Body(VideoFixture("veo-3-done.json")));

        var sink = new RecordingSink();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Providers["g"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = upstream.Url };
            o.Models["omni"] = new ModelOptions
            {
                Provider = "g",
                Model = "gemini-omni-1.2-flash",
                Pricing = new ModelPricing { InputPerMillion = 0.50m, OutputPerMillion = 3.00m, VideoOutputPerMillion = 3.00m },
            };
            o.Models["veo-fast"] = new ModelOptions
            {
                Provider = "g",
                Model = "veo-3.1-fast-generate-001",
                Pricing = new ModelPricing
                {
                    VideoPerSecondByResolution = new() { ["720p"] = 0.10m, ["1080p"] = 0.15m },
                    VideoWithAudioPerSecondByResolution = new() { ["720p"] = 0.15m, ["1080p"] = 0.20m },
                },
            };
            o.Tasks["default"] = new TaskOptions { Model = "omni" };
            o.Video.PollIntervalSeconds = 1;
            o.Video.Tasks["klip-omni"] = new VideoTaskOptions { Model = "omni", Resolution = "720p", DurationSeconds = 4 };
            o.Video.Tasks["klip-veo"] = new VideoTaskOptions { Model = "veo-fast", Resolution = "720p", DurationSeconds = 6, Audio = true };
        }).AddGoogle();

        await using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        var omniStates = new ConcurrentQueue<VideoOperationStatus>();
        var omniResult = await ai.Video("klip-omni").GenerateVideoAsync(
            new VideoGenerationRequest("Fotosynteza w liściu."),
            new VideoGenerationOptions { PollInterval = TimeSpan.FromMilliseconds(5) },
            new SyncProgress(op => omniStates.Enqueue(op.Status)),
            Ct);

        Assert.Contains(VideoOperationStatus.InProgress, omniStates);
        Assert.Contains(VideoOperationStatus.Completed, omniStates);
        Assert.Equal(MinimalMp4Bytes, omniResult.PrimaryVideo.Data.ToArray());
        Assert.Equal(true, omniResult.PrimaryVideo.AdditionalProperties?[ZiarnoKeys.AiGenerated]);
        Assert.Equal("omni", omniResult.PrimaryVideo.AdditionalProperties?[ZiarnoKeys.Model]);
        // (93 * 0.50 + 562 * 3.00 + 23168 * 3.00) / 1_000_000 = 0.0712365 USD
        Assert.Equal(0.0712365m, omniResult.Cost);

        var veoResult = await ai.Video("klip-veo").GenerateVideoAsync(
            new VideoGenerationRequest("Bitwa historyczna z lotu ptaka."),
            new VideoGenerationOptions { PollInterval = TimeSpan.FromMilliseconds(5) },
            cancellationToken: Ct);

        // 6 s * 0.15 USD/s (720p with audio) = 0.90 USD
        Assert.Equal(0.90m, veoResult.Cost);
        Assert.Equal(true, veoResult.PrimaryVideo.AdditionalProperties?[ZiarnoKeys.AiGenerated]);

        Assert.Equal(2, sink.Records.Count);
        Assert.All(sink.Records, r =>
        {
            Assert.Equal("video-generation", r.Operation);
            Assert.True(r.Success);
            Assert.Equal(1, r.Videos);
            Assert.True(r.VideoDurationMs >= 4_000);
        });
    }

    [Fact]
    public async Task Video_durable_zv1_handle_and_durable_budget_reservation_survive_an_IZiarno_restart()
    {
        await using var upstream = new FaultyProvider(
            FaultyReply.Body(VideoFixture("omni-text-1-start.json")),
            FaultyReply.Body(VideoFixture("omni-text-3-completed.json")));

        var sharedBudget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1.00m));
        var sink = new RecordingSink();

        ServiceProvider BuildHost()
        {
            var services = new ServiceCollection();
            services.AddSingleton<ILlmBudget>(sharedBudget);
            services.AddSingleton<ILlmUsageSink>(sink);
            services.AddZiarno(o =>
            {
                o.Providers["g"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = upstream.Url };
                o.Models["omni"] = new ModelOptions
                {
                    Provider = "g",
                    Model = "gemini-omni-1.2-flash",
                    Pricing = new ModelPricing { InputPerMillion = 0.50m, OutputPerMillion = 3.00m, VideoOutputPerMillion = 3.00m },
                };
                o.Tasks["default"] = new TaskOptions { Model = "omni" };
                o.Video.Tasks["klip"] = new VideoTaskOptions { Model = "omni", Resolution = "720p", DurationSeconds = 4 };
            }).AddGoogle();
            return services.BuildServiceProvider();
        }

        string durableHandle;
        decimal reservedEstimate;
        await using (var host1 = BuildHost())
        using (LlmBudget.For(new BudgetSubject("szkola-gdansk", "nauczyciel-42")))
        {
            var started = await host1.GetRequiredService<IZiarno>().Video("klip")
                .StartVideoAsync(new VideoGenerationRequest("Ruch planet wokół Słońca."), cancellationToken: Ct);
            durableHandle = started.OperationId;
            reservedEstimate = sharedBudget.Spent("szkola-gdansk").Today;
            Assert.StartsWith("zv1:", durableHandle, StringComparison.Ordinal);
            Assert.Equal(VideoOperationStatus.InProgress, started.Status);
            Assert.True(reservedEstimate > 0.05m);
        }

        // A new IZiarno instance (simulates collection in a worker after a restart). The same payer collects the handle: collection without
        // a payer context, or in the context of another tenant, is refused.
        await using (var host2 = BuildHost())
        using (LlmBudget.For(new BudgetSubject("szkola-gdansk", "nauczyciel-42")))
        {
            var completed1 = await host2.GetRequiredService<IZiarno>().Video("klip").GetVideoAsync(durableHandle, Ct);
            var completed2 = await host2.GetRequiredService<IZiarno>().Video("klip").GetVideoAsync(durableHandle, Ct);

            Assert.Equal(VideoOperationStatus.Completed, completed1.Status);
            Assert.Equal(VideoOperationStatus.Completed, completed2.Status);
            Assert.Equal(0.0712365m, sharedBudget.Spent("szkola-gdansk").Today);

            var record = Assert.Single(sink.Records);
            Assert.Equal("szkola-gdansk", record.Tenant);
            Assert.Equal("nauczyciel-42", record.User);
            Assert.Equal(0.0712365m, record.Cost);
        }
    }

    [Fact]
    public async Task Video_failover_of_the_whole_request_to_the_fallback_model_and_the_free_CheckAsync_probe()
    {
        await using var failingOmni = new FaultyProvider(
            FaultyReply.Status(503, """{"error":{"code":503,"message":"Model overloaded","status":"UNAVAILABLE"}}"""),
            FaultyReply.Status(503, """{"error":{"code":503,"message":"Model overloaded","status":"UNAVAILABLE"}}"""));
        await using var healthyVeo = new FaultyProvider(
            FaultyReply.Body(VideoFixture("veo-1-start.json")),
            FaultyReply.Body(VideoFixture("veo-3-done.json")),
            FaultyReply.Body("""{"name":"publishers/google/models/veo-3.1-lite-generate-001","versionId":"default"}"""));

        var sink = new RecordingSink();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmUsageSink>(sink);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["g-bad"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = failingOmni.Url };
            o.Providers["g-ok"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = healthyVeo.Url };
            o.Models["omni"] = new ModelOptions
            {
                Provider = "g-bad",
                Model = "gemini-omni-1.2-flash",
                Pricing = new ModelPricing { InputPerMillion = 0.50m, OutputPerMillion = 3.00m, VideoOutputPerMillion = 3.00m },
            };
            o.Models["veo-lite"] = new ModelOptions
            {
                Provider = "g-ok",
                Model = "veo-3.1-lite-generate-001",
                Pricing = new ModelPricing { VideoPerSecond = 0.05m },
            };
            o.Tasks["default"] = new TaskOptions { Model = "omni" };
            o.Video.Tasks["klip"] = new VideoTaskOptions
            {
                Model = "omni",
                Fallback = ["veo-lite"],
                Resolution = "720p",
                DurationSeconds = 4,
            };
        }).AddGoogle();

        await using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        var result = await ai.Video("klip").GenerateVideoAsync(
            new VideoGenerationRequest("Doświadczenie z wahadłem."),
            new VideoGenerationOptions { PollInterval = TimeSpan.FromMilliseconds(5) },
            cancellationToken: Ct);

        Assert.Equal("veo-lite", result.ModelAlias);
        Assert.Equal(0.20m, result.Cost);
        Assert.Equal(2, sink.Records.Count);
        Assert.False(sink.Records[0].Success);
        Assert.Equal("omni", sink.Records[0].Model);
        Assert.True(sink.Records[1].Success);
        Assert.Equal("veo-lite", sink.Records[1].Model);

        var checks = await ai.CheckAsync(["klip"], cancellationToken: Ct);
        var videoCheck = Assert.Single(checks);
        Assert.Equal("video", videoCheck.Kind);
        Assert.True(videoCheck.Ok, videoCheck.Error);
        Assert.Equal("veo-lite", videoCheck.AnsweredBy);
        Assert.Equal(0m, videoCheck.Cost);
    }

    private sealed class RecordingSink : ILlmUsageSink
    {
        private readonly ConcurrentQueue<LlmUsageRecord> _queue = new();

        public IReadOnlyList<LlmUsageRecord> Records => [.. _queue];

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            _queue.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyncProgress(Action<VideoOperation> handler) : IProgress<VideoOperation>
    {
        public void Report(VideoOperation value) => handler(value);
    }
}

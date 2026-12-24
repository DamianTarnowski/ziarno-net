using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Multi-scene narrator: an error in a scene does not lose the scenes already paid for (<see cref="NarrationException"/>), resuming
/// through <see cref="NarrationOptions.CompletedScenes"/> does not pay a second time, and scenes with a different sample rate or channel
/// count are resampled with a filter (<see cref="PcmResampler"/>) instead of linear interpolation or an exception. The responses are real
/// Gemini TTS recordings from <c>Fixtures/speech</c> with the PCM audio replaced by audio of known length (as in <see cref="NarrationAndVideoTests"/>).
/// </summary>
public sealed class NarrationResumeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly NarrationScript Script = new(
    [
        new NarrationScene("scena-1", [new NarrationLine("Nauczyciel", "Spójrzmy na wzór."), new NarrationLine("Uczen", "Rozumiem!")], "Wstęp"),
        new NarrationScene("scena-2", [new NarrationLine("Nauczyciel", "Podsumujmy wyniki doświadczenia.")], "Podsumowanie"),
    ]);

    private static readonly NarrationOptions Pause250 = new() { DefaultScenePause = TimeSpan.FromMilliseconds(250) };

    [Fact]
    public async Task Error_in_the_second_scene_carries_the_paid_first_scene_and_resuming_does_not_pay_for_it_again()
    {
        NarrationException failure;
        await using (var upstream = new FaultyProvider(
            FaultyReply.Body(TtsFixture("gemini-tts-dialog.json", 24_000, 1, 24_000, 1000)),
            FaultyReply.ServerError()))
        {
            await using var sp = BuildHost(upstream);
            failure = await Assert.ThrowsAsync<NarrationException>(() =>
                sp.GetRequiredService<IZiarno>().NarrateAsync("lektor", Script, Pause250, Ct));
            Assert.Equal(2, upstream.Connections);
        }

        Assert.Equal(1, failure.FailedSceneIndex);
        Assert.Equal("scena-2", failure.FailedSceneId);
        var done = Assert.Single(failure.CompletedScenes);
        Assert.Equal("scena-1", done.SceneId);
        Assert.Equal(48_000, done.Audio.Data.Length);         // 24,000 PCM16 samples of scene 1
        Assert.True(done.Cost > 0m);
        Assert.Equal(done.Cost, failure.CompletedCost);
        var inner = Assert.IsType<LlmException>(failure.InnerException);
        Assert.Equal(LlmErrorKind.ServerError, inner.Kind);

        // Resuming: the provider receives only scene 2, and the timeline is the same as for a recording made in one go.
        await using var resumed = new FaultyProvider(FaultyReply.Body(TtsFixture("gemini-tts-single.json", 24_000, 1, 12_000, 2000)));
        await using var sp2 = BuildHost(resumed);
        var result = await sp2.GetRequiredService<IZiarno>().NarrateAsync(
            "lektor",
            Script,
            new NarrationOptions { DefaultScenePause = TimeSpan.FromMilliseconds(250), CompletedScenes = failure.CompletedScenes },
            Ct);

        Assert.Equal(1, resumed.Connections);
        Assert.DoesNotContain("Rozumiem", resumed.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("Podsumujmy wyniki", resumed.Bodies[0], StringComparison.Ordinal);
        Assert.True(result.Scenes[0].Reused);
        Assert.False(result.Scenes[1].Reused);
        Assert.Equal(TimeSpan.FromMilliseconds(1_750), result.TotalDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(1_250), result.Scenes[1].Start);
        Assert.Equal(done.Cost + result.Scenes[1].Cost, result.Cost);
        Assert.Equal(84_000, SpeechAudio.ReadWav(result.WavBytes).Data.Length);
    }

    [Fact]
    public async Task Completed_scene_with_changed_lines_is_recorded_again()
    {
        var stale = new NarrationSceneAudio(
            "scena-1",
            [new NarrationLine("Nauczyciel", "Inny tekst.")],
            new PcmAudio(new byte[48_000], 24_000),
            "tts",
            0.01m,
            "USD");

        await using var upstream = new FaultyProvider(
            FaultyReply.Body(TtsFixture("gemini-tts-dialog.json", 24_000, 1, 24_000, 1000)),
            FaultyReply.Body(TtsFixture("gemini-tts-single.json", 24_000, 1, 12_000, 2000)));
        await using var sp = BuildHost(upstream);

        var result = await sp.GetRequiredService<IZiarno>().NarrateAsync(
            "lektor", Script, new NarrationOptions { CompletedScenes = [stale] }, Ct);

        Assert.Equal(2, upstream.Connections);
        Assert.All(result.Scenes, s => Assert.False(s.Reused));
    }

    [Fact]
    public async Task Scene_48_kHz_stereo_after_a_24_kHz_mono_scene_is_resampled_and_not_rejected()
    {
        // Scene 2 as after a failover to another provider: 48 kHz, two channels, 0.5 s (24,000 frames).
        await using var upstream = new FaultyProvider(
            FaultyReply.Body(TtsFixture("gemini-tts-dialog.json", 24_000, 1, 24_000, 1000)),
            FaultyReply.Body(TtsFixture("gemini-tts-single.json", 48_000, 2, 24_000, 2000)));
        await using var sp = BuildHost(upstream);

        var result = await sp.GetRequiredService<IZiarno>().NarrateAsync("lektor", Script, Pause250, Ct);

        Assert.Equal(24_000, result.SampleRate);
        Assert.Equal(1, result.Channels);
        Assert.Equal(TimeSpan.FromMilliseconds(500), result.Scenes[1].AudioDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(1_750), result.TotalDuration);

        // A constant value of 2000 passes through resampling without a level change (middle of the scene, far from the filter edges).
        var wav = SpeechAudio.ReadWav(result.WavBytes);
        var middle = (int)((1.25 + 0.25) * 24_000) * 2;
        Assert.InRange(BitConverter.ToInt16(wav.Data, middle), 1990, 2010);
    }

    [Fact]
    public void Resampling_a_1_kHz_sine_24_48_24_kHz_has_a_small_RMS_error()
    {
        var original = Sine(24_000, 1_000, 10_000, 1.0);
        var up = PcmResampler.Resample(original, 48_000);
        var back = PcmResampler.Resample(up, 24_000);

        Assert.Equal(48_000 * 2, up.Data.Length);
        Assert.Equal(original.Data.Length, back.Data.Length);

        // Without the edges (the filter has 16 zero crossings per side): RMS error below 0.5% of the amplitude (about −46 dB).
        var error = Rms(original, back, skip: 200, (a, b) => a - b);
        Assert.True(error < 0.005 * 10_000, $"RMS error {error:0.0} at amplitude 10,000.");

        // Upsampling to 48 kHz alone: even samples coincide with the 24 kHz samples and have the same values (within filter accuracy).
        var evenError = 0.0;
        for (var i = 200; i < 23_800; i++)
        {
            var diff = BitConverter.ToInt16(up.Data, i * 4) - BitConverter.ToInt16(original.Data, i * 2);
            evenError += diff * diff;
        }

        Assert.True(Math.Sqrt(evenError / 23_600) < 0.005 * 10_000);
    }

    [Fact]
    public void Tone_above_the_new_Nyquist_frequency_is_suppressed_when_downsampling_48_to_24_kHz()
    {
        // 15 kHz at 48 kHz: after downsampling to 24 kHz (Nyquist 12 kHz) without a filter it comes back as 9 kHz at full amplitude.
        var tone = Sine(48_000, 15_000, 10_000, 1.0);
        var down = PcmResampler.Resample(tone, 24_000);
        var residual = Rms(down, down, skip: 200, (a, _) => a);
        Assert.True(residual < 0.01 * 10_000 / Math.Sqrt(2), $"Residual tone RMS {residual:0.0} (about 7,071 without the filter).");

        // An in-band tone (5 kHz) passes with almost no level change.
        var inBand = PcmResampler.Resample(Sine(48_000, 5_000, 10_000, 1.0), 24_000);
        var level = Rms(inBand, inBand, skip: 200, (a, _) => a);
        Assert.InRange(level, 0.97 * 10_000 / Math.Sqrt(2), 1.03 * 10_000 / Math.Sqrt(2));
    }

    [Fact]
    public void Resampling_22050_to_24000_keeps_the_length_and_the_level()
    {
        var input = Sine(22_050, 440, 8_000, 0.5);
        var output = PcmResampler.Resample(input, 24_000);
        Assert.Equal(12_000 * 2, output.Data.Length);
        var level = Rms(output, output, skip: 300, (a, _) => a);
        Assert.InRange(level, 0.98 * 8_000 / Math.Sqrt(2), 1.02 * 8_000 / Math.Sqrt(2));
    }

    private static PcmAudio Sine(int sampleRate, double frequency, double amplitude, double seconds)
    {
        var samples = (int)(sampleRate * seconds);
        var data = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * frequency * i / sampleRate));
            BitConverter.TryWriteBytes(data.AsSpan(i * 2), value);
        }

        return new PcmAudio(data, sampleRate);
    }

    private static double Rms(PcmAudio a, PcmAudio b, int skip, Func<int, int, int> combine)
    {
        var count = Math.Min(a.Data.Length, b.Data.Length) / 2;
        var sum = 0.0;
        var n = 0;
        for (var i = skip; i < count - skip; i++)
        {
            double value = combine(BitConverter.ToInt16(a.Data, i * 2), BitConverter.ToInt16(b.Data, i * 2));
            sum += value * value;
            n++;
        }

        return Math.Sqrt(sum / n);
    }

    /// <summary>A real Gemini TTS recording with WAV audio of known length, sample rate and channel count.</summary>
    private static string TtsFixture(string fileName, int sampleRate, int channels, int frames, short sampleValue)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", fileName);
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        var pcm = new byte[frames * channels * 2];
        for (var i = 0; i < frames * channels; i++)
        {
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), sampleValue);
        }

        var wav = SpeechAudio.ToWav(new PcmAudio(pcm, sampleRate, channels));
        node["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["data"] = Convert.ToBase64String(wav);
        return node.ToJsonString();
    }

    private static ServiceProvider BuildHost(FaultyProvider upstream)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["g"] = new ProviderOptions { Type = GoogleProvider.GeminiApiType, ApiKey = "test-key", Endpoint = upstream.Url };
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
        return services.BuildServiceProvider();
    }
}

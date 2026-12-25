using System.Buffers.Binary;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Speech;
using Ziarno.Testing;
using Ziarno.Video;

namespace Ziarno.Tests;

/// <summary>Speech text, duration and subtitle alignment.</summary>
public sealed class SpeechFormatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Vertical bars in a formula do not make a table.</summary>
    [Theory]
    [InlineData("|-5| = 5", "|-5| = 5")]
    [InlineData("Odcinek |AB| = 5 cm", "Odcinek |AB| = 5 cm")]
    [InlineData("|x| i |y| są dodatnie", "|x| i |y| są dodatnie")]
    [InlineData("| Netto | 100 zł |", "Netto, 100 zł")]
    [InlineData("Netto | VAT | Brutto", "Netto, VAT, Brutto")]
    [InlineData("|Pozycja|Kwota|\n|---|---:|\n|Netto|100 zł|\n\n|-5| = 5", "Pozycja, Kwota\nNetto, 100 zł\n\n|-5| = 5")]
    [InlineData("Pozycja | Kwota\n--- | ---\nNetto | 100 zł", "Pozycja, Kwota\nNetto, 100 zł")]
    public void Vertical_bars_in_math_remain_intact(string text, string expected) => Assert.Equal(expected, SpeechText.ToSpeakable(text));

    [Theory]
    [InlineData("***art. 15* ust. 1** ustawy", "art. 15 ust. 1 ustawy")]
    [InlineData("***art. 15** ust. 1* ustawy", "art. 15 ust. 1 ustawy")]
    [InlineData("***całość*** i **część**", "całość i część")]
    [InlineData("2***3 = 8", "2***3 = 8")]
    [InlineData("*** odstęp", "*** odstęp")]
    public void Emphasis_markers_can_close_separately(string text, string expected) => Assert.Equal(expected, SpeechText.ToSpeakable(text));

    /// <summary>A footnote number stays separate from a bold number when citations are retained.</summary>
    [Theory]
    [InlineData("Kwota **15**[1](https://a.pl) zł", "Kwota 15 1 zł")]
    [InlineData("Kwota 15[1](https://a.pl) zł", "Kwota 15 1 zł")]
    [InlineData("Kwota **netto**[1](https://a.pl)", "Kwota netto1")]
    public void Footnote_after_a_bold_number(string text, string expected) =>
        Assert.Equal(expected, SpeechText.ToSpeakable(text, new SpeechTextOptions { StripCitations = false }));

    /// <summary>Use the encoded sample format when estimating duration for a budget reservation.</summary>
    [Theory]
    [InlineData(1, 16, 48_000, 2, 0)]
    [InlineData(1, 24, 48_000, 2, 0)]
    [InlineData(1, 8, 16_000, 1, 0)]
    [InlineData(3, 32, 48_000, 2, 0)]
    [InlineData(-2, 24, 48_000, 1, 0)]
    [InlineData(6, 8, 8_000, 1, 8_000)]
    public void Wave_duration_uses_the_sample_format(short format, short bits, int rate, short channels, int bytesPerSecond)
    {
        var perSecond = bytesPerSecond > 0 ? bytesPerSecond : rate * channels * bits / 8;

        Assert.Equal(2.0, SpeechAudio.WavDuration(Wav(format, bits, rate, channels, perSecond, 2 * perSecond)).TotalSeconds, 3);
    }

    [Fact]
    public void Joining_audio_still_requires_PCM16() =>
        Assert.Throws<FormatException>(() => SpeechAudio.ReadWav(Wav(1, 24, 48_000, 1, 144_000, 144_000)));

    /// <summary>Only spoken text gets a cue and takes up time.</summary>
    [Fact]
    public async Task Subtitles_follow_the_spoken_text()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", "gemini-tts-dialog.json"), Ct))!;
        node["candidates"]![0]!["content"]!["parts"]![0]!["inlineData"]!["data"] = Convert.ToBase64String(SpeechAudio.ToWav(new PcmAudio(new byte[48_000], 24_000)));
        await using var upstream = new FaultyProvider(FaultyReply.Body(node.ToJsonString()));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["g"] = new ProviderOptions { Type = "GeminiApi", ApiKey = "test-key", Endpoint = upstream.Url };
            o.Models["tts"] = new ModelOptions { Provider = "g", Model = "gemini-3.8-flash-tts" };
            o.Tasks["default"] = new TaskOptions { Model = "tts" };
            o.Speech.TextToSpeech["lektor"] = new TextToSpeechTaskOptions
            {
                Model = "tts",
                Voices = new() { ["Nauczyciel"] = new() { ["tts"] = "Kore" }, ["Uczen"] = new() { ["tts"] = "Puck" } },
            };
        }).AddGoogle();
        await using var host = services.BuildServiceProvider();
        var script = new NarrationScript(
        [
            new NarrationScene("s",
            [
                new NarrationLine("Nauczyciel", "**Uwaga**"),
                new NarrationLine("Nauczyciel", "[1]"),
                new NarrationLine("Uczen", "Słuch [wzór](https://przyklad.pl/bardzo/dlugi/adres/strony/ze/wzorem)"),
            ]),
        ]);

        var result = await host.GetRequiredService<IZiarno>().NarrateAsync(
            "lektor", script, new NarrationOptions { SpeechOptions = new ZiarnoTextToSpeechOptions { StripMarkdown = true } }, Ct);

        Assert.Equal([(0, "Uwaga"), (2, "Słuch wzór")], result.Cues.Select(c => (c.LineIndex, c.Text)));
        Assert.Equal(TimeSpan.FromSeconds(1.0 * 5 / 14).TotalSeconds, result.Cues[0].End.TotalSeconds, 2);   // letters without markup or URLs
        Assert.Equal(result.TotalDuration, result.Cues[1].End);
    }

    private static byte[] Wav(short format, short bits, int rate, short channels, int bytesPerSecond, int length)
    {
        var wav = new byte[44 + length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), format);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), bytesPerSecond);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), (short)(channels * bits / 8));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), bits);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), length);
        return wav;
    }
}

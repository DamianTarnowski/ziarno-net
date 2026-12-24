using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// <c>ai.CheckAsync()</c> with voice and speech tasks, without models: local providers (<see cref="FaultyProvider"/>) answer with
/// recordings of real calls: gpt-4o-mini-tts synthesis (SSE), gpt-transcribe transcription of the embedded recording "Dzień dobry." and
/// of another sentence, and a realtime session confirmation (session.updated of gpt-realtime-2.1-mini). There is also a silent voice
/// provider with its own check timeout, and filtering of tasks by name.
/// </summary>
public sealed class VoiceChecksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FixturePath(params string[] parts) => Path.Combine([AppContext.BaseDirectory, "Fixtures", .. parts]);

    private static ServiceProvider Host(FaultyProvider tts, FaultyProvider stt, FaultyProvider sttOther, FaultyProvider realtime, FaultyProvider silent)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["tts"] = new() { Type = "OpenAI", Endpoint = tts.Url + "v1", ApiKey = "k" };
            o.Providers["stt"] = new() { Type = "OpenAI", Endpoint = stt.Url + "v1", ApiKey = "k" };
            o.Providers["stt-inny"] = new() { Type = "OpenAI", Endpoint = sttOther.Url + "v1", ApiKey = "k" };
            o.Providers["rt"] = new() { Type = "OpenAI", Endpoint = realtime.Url + "v1", ApiKey = "k" };
            o.Providers["cichy"] = new() { Type = "OpenAI", Endpoint = silent.Url + "v1", ApiKey = "k" };
            o.Models["gpt-tts"] = new() { Provider = "tts", Model = "gpt-4o-mini-tts", Pricing = new() { InputPerMillion = 0.60m, AudioOutputPerMillion = 12m } };
            o.Models["gpt-transcribe"] = new() { Provider = "stt", Model = "gpt-transcribe", Pricing = new() { AudioInputPerMinute = 0.0045m } };
            o.Models["transcribe-inny"] = new() { Provider = "stt-inny", Model = "gpt-4o-transcribe" };
            o.Models["rt-mini"] = new() { Provider = "rt", Model = "gpt-realtime-2.1-mini" };
            o.Models["rt-cichy"] = new() { Provider = "cichy", Model = "gpt-realtime-2.1-mini" };
            o.Speech.TextToSpeech["tts"] = new() { Model = "gpt-tts", Voice = "coral" };
            o.Speech.SpeechToText["stt"] = new() { Model = "gpt-transcribe", Language = "pl" };
            o.Speech.SpeechToText["stt-inny"] = new() { Model = "transcribe-inny" };
            o.Realtime.Tasks["glos"] = new() { Model = "rt-mini", Voice = "marin" };
            o.Realtime.Tasks["glos-cichy"] = new() { Model = "rt-cichy", Voice = "marin", CheckTimeoutSeconds = 1 };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Voice_synthesis_and_transcription_on_recordings_with_a_custom_timeout_and_a_filter()
    {
        await using var tts = new FaultyProvider(FaultyReply.Body(File.ReadAllText(FixturePath("speech", "openai-tts-sse.txt")), "text/event-stream"));
        await using var stt = new FaultyProvider(FaultyReply.FromFile(FixturePath("speech", "openai-stt-greeting.json")));
        await using var sttOther = new FaultyProvider(FaultyReply.FromFile(FixturePath("speech", "openai-stt-tokens.json"))); // "Ile to jest dwa plus dwa?"
        var handshake = File.ReadLines(FixturePath("realtime-text-mini.jsonl")).Take(2).ToList();       // session.created, session.updated
        await using var realtime = new FaultyProvider(FaultyReply.WebSocket(handshake));
        await using var silent = new FaultyProvider(FaultyReply.WebSocket());
        await using var host = Host(tts, stt, sttOther, realtime, silent);
        var ai = host.GetRequiredService<IZiarno>();

        var checks = await ai.CheckAsync(cancellationToken: Ct);

        var synthesis = checks.Single(c => c.Kind == "synthesis" && c.Name == "tts");
        Assert.True(synthesis.Ok, synthesis.Error);
        Assert.Equal("gpt-tts", synthesis.AnsweredBy);
        Assert.True(synthesis.Cost > 0);
        Assert.Contains(ZiarnoChecks.SpeechCheckText, Assert.Single(tts.Bodies), StringComparison.Ordinal);

        var transcription = checks.Single(c => c.Kind == "transcription" && c.Name == "stt");
        Assert.True(transcription.Ok, transcription.Error);
        Assert.Equal("gpt-transcribe", transcription.AnsweredBy);
        Assert.Equal(0.0045m / 60, transcription.Cost); // "usage: duration 1 s" from the recording
        var other = checks.Single(c => c.Name == "stt-inny");
        Assert.False(other.Ok);
        Assert.Equal("the recording 'Dzień dobry.' was transcribed as 'Ile to jest dwa plus dwa?'", other.Error);

        var voice = checks.Single(c => c.Kind == "voice" && c.Name == "glos");
        Assert.True(voice.Ok, voice.Error);
        Assert.Equal("rt-mini", voice.AnsweredBy);
        Assert.Equal(0m, voice.Cost);                    // a session without a response
        var sent = Assert.Single(realtime.Requests, r => r.IsWebSocket);
        var quiet = checks.Single(c => c.Name == "glos-cichy");
        Assert.Equal((false, "no response within 1 s"), (quiet.Ok, quiet.Error));  // the task's CheckTimeoutSeconds applies before the 15 s connection timeout
        Assert.True(quiet.Duration < TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(checks, c => c.Kind == "task"); // no chat tasks, only voice and speech

        // The task list selects by name across all kinds; a name outside chat does not give an "unknown task" error.
        var only = await ai.CheckAsync(["stt"], cancellationToken: Ct);
        Assert.Equal(("transcription", "stt", true), (Assert.Single(only).Kind, only[0].Name, only[0].Ok));
        Assert.NotNull(sent);
    }

    [Fact]
    public void Speech_and_voice_check_timeout_is_explicit_from_the_call_or_computed()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), ZiarnoChecks.SpeechCheckTimeout(null, null, 1));
        Assert.Equal(TimeSpan.FromSeconds(60), ZiarnoChecks.SpeechCheckTimeout(null, 20, 2));            // 2 × 20 + 15 < 60
        Assert.Equal(TimeSpan.FromSeconds(255), ZiarnoChecks.SpeechCheckTimeout(null, 120, 2));          // recording in the background: 2 models × 120 s + 15
        Assert.Equal(TimeSpan.FromSeconds(9), ZiarnoChecks.SpeechCheckTimeout(null, 120, 2, TimeSpan.FromSeconds(9)));
        Assert.Equal(TimeSpan.FromSeconds(30), ZiarnoChecks.SpeechCheckTimeout(30, 120, 2, TimeSpan.FromSeconds(9)));

        var route = new RealtimeTaskRoute("glos", [new RealtimeModelRoute("a", "p", "OpenAI", "gpt-realtime-2.1", null, null, null, null), new RealtimeModelRoute("b", "p", "OpenAI", "gpt-realtime-2.1", null, null, null, null)],
            new RealtimeTaskOptions(), 0, null) { ConnectTimeoutSeconds = 30 };
        Assert.Equal(TimeSpan.FromSeconds(75), ZiarnoChecks.RealtimeCheckTimeout(route));                // failover: 2 × 30 + 15
        Assert.Equal(TimeSpan.FromSeconds(60), ZiarnoChecks.RealtimeCheckTimeout(route with { ConnectTimeoutSeconds = 15 }));
    }

    [Fact]
    public void CheckTimeoutSeconds_is_validated_in_voice_and_speech_tasks()
    {
        var options = new ZiarnoOptions();
        options.Providers["openai"] = new() { Type = "OpenAI", ApiKey = "k" };
        options.Models["gpt-tts"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts" };
        options.Models["rt"] = new() { Provider = "openai", Model = "gpt-realtime-2.1" };
        options.Speech.TextToSpeech["tts"] = new() { Model = "gpt-tts", Voice = "coral", CheckTimeoutSeconds = 0 };
        options.Speech.SpeechToText["stt"] = new() { Model = "gpt-tts", CheckTimeoutSeconds = -1 };
        options.Realtime.Tasks["glos"] = new() { Model = "rt", Voice = "marin", CheckTimeoutSeconds = 0 };
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers = options.Providers;
            o.Models = options.Models;
            o.Speech = options.Speech;
            o.Realtime = options.Realtime;
        }).AddOpenAI();
        using var host = services.BuildServiceProvider();

        var error = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(() => host.GetRequiredService<IZiarno>());
        Assert.Contains("Speech:TextToSpeech:tts:CheckTimeoutSeconds must be positive", error.Message, StringComparison.Ordinal);
        Assert.Contains("Speech:SpeechToText:stt:CheckTimeoutSeconds must be positive", error.Message, StringComparison.Ordinal);
        Assert.Contains("Realtime:Tasks:glos:CheckTimeoutSeconds must be positive", error.Message, StringComparison.Ordinal);
    }
}

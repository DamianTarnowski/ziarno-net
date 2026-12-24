using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The voice cast of synthesis tasks: the check in <c>ai.CheckAsync()</c> speaks with a voice from the cast (without a voice, Azure Speech
/// fails with a missing voice error); a cast entry can be removed by a configuration overlay (an empty value, or "-" from an environment
/// variable); an entry for a model outside the route is a warning and does not stop startup; a missing voice for a model of the route is
/// still an error. Local providers (<see cref="FaultyProvider"/>) replay recordings of real responses (<c>Fixtures/speech</c>).
/// </summary>
public sealed class SpeechCastTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", name);

    [Fact]
    public async Task Azure_Speech_synthesis_check_speaks_with_a_voice_from_the_cast()
    {
        await using var azure = new FaultyProvider(FaultyReply.Body(File.ReadAllBytes(Fixture("azure-tts-raw.pcm")), "audio/basic"));
        using var host = Host(o =>
        {
            o.Providers["azure-speech"] = new() { Type = OpenAIProvider.AzureSpeechType, Endpoint = azure.Url, ApiKey = "klucz" };
            o.Models["azure-hd"] = new() { Provider = "azure-speech", Model = "dragon-hd", Pricing = new() { CharactersPerMillion = 22m } };
            o.Speech.TextToSpeech["glosowki"] = new()
            {
                Model = "azure-hd",
                Language = "pl-PL",
                Voices = Cast(("Zosia", "azure-hd", "en-US-Emma:DragonHDLatestNeural"), ("Kuba", "azure-hd", "en-US-Andrew:DragonHDLatestNeural")),
            };
        });

        var check = Assert.Single(await host.GetRequiredService<IZiarno>().CheckAsync(["glosowki"], cancellationToken: Ct));

        Assert.True(check.Ok, check.Error);
        Assert.Equal("azure-hd", check.AnsweredBy);
        Assert.Equal(ZiarnoChecks.SpeechCheckText.Length * 22m / 1_000_000m, check.Cost);    // about 0.0003 USD for 12 characters
        var ssml = Assert.Single(azure.Bodies);
        Assert.Contains("name=\"en-US-Andrew:DragonHDLatestNeural\"", ssml, StringComparison.Ordinal);   // "Kuba" is the first character by name
        Assert.Contains(ZiarnoChecks.SpeechCheckText, ssml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Synthesis_check_uses_the_task_default_voice_before_the_cast_and_the_voice_of_the_model_after_failover()
    {
        await using var broken = new FaultyProvider(FaultyReply.ServerError(503));
        await using var openai = new FaultyProvider(FaultyReply.Body(File.ReadAllText(Fixture("openai-tts-sse.txt")), "text/event-stream"));
        using var host = Host(o =>
        {
            o.Providers["zepsuty"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = broken.Url + "v1", ApiKey = "k" };
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = openai.Url + "v1", ApiKey = "k" };
            o.Models["tts-zly"] = new() { Provider = "zepsuty", Model = "gpt-4o-mini-tts" };
            o.Models["gpt-tts"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts" };
            o.Speech.TextToSpeech["dialogi"] = new()
            {
                Model = "tts-zly",
                Fallback = ["gpt-tts"],
                Voice = "Zosia",
                Voices = Cast(("Kuba", "tts-zly", "onyx"), ("Kuba", "gpt-tts", "ash"), ("Zosia", "tts-zly", "nova"), ("Zosia", "gpt-tts", "coral")),
            };
        });

        var check = Assert.Single(await host.GetRequiredService<IZiarno>().CheckAsync(["dialogi"], cancellationToken: Ct));

        Assert.True(check.Ok, check.Error);
        Assert.Equal("gpt-tts", check.AnsweredBy);
        Assert.Contains("\"voice\":\"nova\"", Assert.Single(broken.Bodies), StringComparison.Ordinal);   // the character's voice on the primary model
        Assert.Contains("\"voice\":\"coral\"", Assert.Single(openai.Bodies), StringComparison.Ordinal);  // the same character on the fallback
    }

    [Fact]
    public void Default_voice_of_the_route_skips_removed_characters()
    {
        using var host = Host(o =>
        {
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, ApiKey = "k" };
            o.Models["gpt-tts"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts" };
            o.Speech.TextToSpeech["a"] = new() { Model = "gpt-tts", Voices = Cast(("Ala", "gpt-tts", "-"), ("Bartek", "gpt-tts", "ash")) };
            o.Speech.TextToSpeech["b"] = new() { Model = "gpt-tts" };
            o.Speech.TextToSpeech["c"] = new() { Model = "gpt-tts", Voice = "-", Voices = Cast(("Ala", "gpt-tts", "coral")) };
        });
        var ai = host.GetRequiredService<IZiarno>();

        Assert.Equal("Bartek", ai.TextToSpeechRoute("a").DefaultVoice);
        Assert.Null(ai.TextToSpeechRoute("b").DefaultVoice);
        Assert.Equal("Ala", ai.TextToSpeechRoute("c").DefaultVoice);
        Assert.Equal("Ala", ai.TextToSpeechRoute("a").VoiceFor("Ala", ai.TextToSpeechRoute("a").Primary));   // a removed entry: the name is unchanged
        Assert.Null(ai.TextToSpeechRoute("c").VoiceFor("-", ai.TextToSpeechRoute("c").Primary));            // "-" does not go to the provider
    }

    /// <summary>
    /// A file has a cast for Azure Speech and Gemini, and a test (or an environment) replaces the route with OpenAI alone. Entries for models
    /// outside the route do not stop startup (a warning), and an environment variable with "-" or an overlay with an empty value removes an
    /// entry; a character whose entries are all removed disappears from the cast.
    /// </summary>
    [Fact]
    public void Configuration_overlay_removes_cast_entries_and_entries_outside_the_route_only_warn()
    {
        const string prefix = "ZIARNO_TEST_CAST_";
        Environment.SetEnvironmentVariable(prefix + "Ziarno__Speech__TextToSpeech__dialogi__Voices__Kuba__azure-hd", "-");
        Environment.SetEnvironmentVariable(prefix + "Ziarno__Speech__TextToSpeech__dialogi__Voices__Ola__gpt-tts", "-");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Ziarno:Providers:openai:Type"] = "OpenAI",
                    ["Ziarno:Providers:openai:ApiKey"] = "k",
                    ["Ziarno:Models:gpt-tts:Provider"] = "openai",
                    ["Ziarno:Models:gpt-tts:Model"] = "gpt-4o-mini-tts",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Model"] = "azure-hd",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Zosia:azure-hd"] = "en-US-Emma:DragonHDLatestNeural",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Zosia:gemini-tts"] = "Leda",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Zosia:gpt-tts"] = "coral",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Kuba:azure-hd"] = "en-US-Andrew:DragonHDLatestNeural",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Kuba:gpt-tts"] = "ash",
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Ola:gpt-tts"] = "nova",
                })
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Ziarno:Speech:TextToSpeech:dialogi:Model"] = "gpt-tts",                    // the route is replaced in the test
                    ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Zosia:gemini-tts"] = "",         // an overlay with an empty value
                })
                .AddEnvironmentVariables(prefix)
                .Build();
            var services = new ServiceCollection();
            services.AddZiarno(configuration).AddOpenAI();
            using var host = services.BuildServiceProvider();
            var ai = host.GetRequiredService<IZiarno>();     // startup without a validation error

            var options = host.GetRequiredService<IOptions<ZiarnoOptions>>().Value;
            var warnings = SpeechCatalog.CastWarnings(options);
            Assert.Equal(
                [
                    "Speech:TextToSpeech:dialogi:Voices:Ola: all entries are removed (empty or '-') — the character is left out of the cast.",
                    "Speech:TextToSpeech:dialogi:Voices:Zosia:azure-hd: 'azure-hd' is neither a model of this task nor its provider — entry ignored.",
                ],
                warnings.Order(StringComparer.Ordinal));
            var route = ai.TextToSpeechRoute("dialogi");
            Assert.Equal("coral", route.VoiceFor("Zosia", route.Primary));
            Assert.Equal("ash", route.VoiceFor("Kuba", route.Primary));
            Assert.Equal("Kuba", route.DefaultVoice);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "Ziarno__Speech__TextToSpeech__dialogi__Voices__Kuba__azure-hd", null);
            Environment.SetEnvironmentVariable(prefix + "Ziarno__Speech__TextToSpeech__dialogi__Voices__Ola__gpt-tts", null);
        }
    }

    /// <summary>
    /// The removal marker in configuration attached with <c>AddConfiguration</c> (<c>ChainedConfigurationProvider</c>). As of
    /// Microsoft.Extensions.Configuration 11 an empty value from attached configuration overrides earlier sources; in 10.x it was treated as
    /// a missing value, so "removing" with an empty entry silently kept the old voice. "-" removes the entry in both versions. The behavior
    /// depends on the loaded Microsoft.Extensions.Configuration assembly, not on the Ziarno TFM: an ASP.NET Core 11 application gets
    /// version 11 from the shared framework, and a console application gets the version of the package (10.0.x here).
    /// </summary>
    [Fact]
    public void Removal_marker_in_attached_configuration_dash_always_works_empty_value_since_version_11()
    {
        var configurationVersion = typeof(ConfigurationBuilder).Assembly.GetName().Version!.Major;
        var emptyOverrides = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["k"] = "stara" })
            .AddConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["k"] = "" }).Build())
            .Build()["k"] == "";
        Assert.Equal(configurationVersion >= 11, emptyOverrides);   // the .NET 11 change applies exactly where the assembly is version 11
        TestContext.Current.TestOutputHelper?.WriteLine($"Microsoft.Extensions.Configuration {typeof(ConfigurationBuilder).Assembly.GetName().Version}, empty value overrides: {emptyOverrides}");

        var overlay = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Kuba:gpt-tts"] = "-",
                ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Ola:gpt-tts"] = "",
            })
            .Build();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ziarno:Providers:openai:Type"] = "OpenAI",
                ["Ziarno:Providers:openai:ApiKey"] = "k",
                ["Ziarno:Models:gpt-tts:Provider"] = "openai",
                ["Ziarno:Models:gpt-tts:Model"] = "gpt-4o-mini-tts",
                ["Ziarno:Speech:TextToSpeech:dialogi:Model"] = "gpt-tts",
                ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Zosia:gpt-tts"] = "coral",
                ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Kuba:gpt-tts"] = "ash",
                ["Ziarno:Speech:TextToSpeech:dialogi:Voices:Ola:gpt-tts"] = "nova",
            })
            .AddConfiguration(overlay)
            .Build();
        var services = new ServiceCollection();
        services.AddZiarno(configuration).AddOpenAI();
        using var host = services.BuildServiceProvider();
        var route = host.GetRequiredService<IZiarno>().TextToSpeechRoute("dialogi");
        var warnings = SpeechCatalog.CastWarnings(host.GetRequiredService<IOptions<ZiarnoOptions>>().Value);

        Assert.Contains("Speech:TextToSpeech:dialogi:Voices:Kuba: all entries are removed (empty or '-') — the character is left out of the cast.", warnings);
        Assert.Equal("coral", route.VoiceFor("Zosia", route.Primary));
        const string olaRemoved = "Speech:TextToSpeech:dialogi:Voices:Ola: all entries are removed (empty or '-') — the character is left out of the cast.";
        if (emptyOverrides)
        {
            Assert.Contains(olaRemoved, warnings);
        }
        else
        {
            Assert.DoesNotContain(olaRemoved, warnings);
            Assert.Equal("nova", route.VoiceFor("Ola", route.Primary));   // 10.x: an empty entry from attached configuration does not remove
        }
    }

    [Fact]
    public void Removed_voice_of_a_model_of_the_route_still_stops_startup()
    {
        var error = Assert.Throws<OptionsValidationException>(() => Host(o =>
        {
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, ApiKey = "k" };
            o.Models["gpt-tts"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts" };
            o.Models["gpt-tts-2"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts" };
            o.Speech.TextToSpeech["dialogi"] = new()
            {
                Model = "gpt-tts",
                Fallback = ["gpt-tts-2"],
                Voices = Cast(("Zosia", "gpt-tts", "coral"), ("Zosia", "gpt-tts-2", "-"), ("Zosia", "inny", "x")),
            };
        }).GetRequiredService<IZiarno>()).Failures.ToList();

        Assert.Contains(error, e => e.Contains("Voices:Zosia: no voice for model 'gpt-tts-2'", StringComparison.Ordinal));
        Assert.DoesNotContain(error, e => e.Contains("'inny'", StringComparison.Ordinal));     // an entry outside the route is only a warning
    }

    private static Dictionary<string, Dictionary<string, string>> Cast(params (string Character, string Model, string Voice)[] entries)
    {
        var cast = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (character, model, voice) in entries)
        {
            if (!cast.TryGetValue(character, out var perModel))
            {
                cast[character] = perModel = new(StringComparer.OrdinalIgnoreCase);
            }

            perModel[model] = voice;
        }

        return cast;
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            configure(o);
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }
}

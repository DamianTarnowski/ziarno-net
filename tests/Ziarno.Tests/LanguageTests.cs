using System.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Assistant;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>The language of the texts that Ziarno writes for a model: English by default, Polish on request, and never a mixture.</summary>
public sealed class LanguageTests
{
    private const string PolishLetters = "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ";

    private static readonly Assembly[] Libraries =
    [
        typeof(IZiarno).Assembly, typeof(OpenAIProvider).Assembly, typeof(AnthropicProvider).Assembly, typeof(GoogleProvider).Assembly,
        typeof(OllamaProvider).Assembly,
    ];

    [Fact]
    public void English_is_the_default_and_its_texts_contain_no_Polish()
    {
        Assert.Equal(ZiarnoLanguage.English, new ZiarnoLanguage());
        using var _ = ZiarnoTexts.Use(ZiarnoLanguage.English);
        var texts = StaticTexts().ToList();
        Assert.True(texts.Count > 20, $"Only {texts.Count} texts were found, the search no longer sees them.");
        Assert.All(texts, t => Assert.True(t.Text.IndexOfAny(PolishLetters.ToCharArray()) < 0, $"{t.Name}: {t.Text}"));
    }

    [Fact]
    public void Polish_texts_replace_the_English_ones()
    {
        var english = Read(ZiarnoLanguage.English);
        var polish = Read(ZiarnoLanguage.Polish);
        var translated = english.Where(t => polish[t.Key] != t.Value).Select(t => t.Key).ToList();

        Assert.True(translated.Count > 20, $"Only {translated.Count} texts change with the language.");
        Assert.Contains($"{nameof(UntrustedData)}.{nameof(UntrustedData.Instructions)}", translated);
        Assert.Contains($"{nameof(Toolbox)}.{nameof(Toolbox.HeldWriteMessage)}", translated);
        Assert.Contains($"{nameof(Toolbox)}.{nameof(Toolbox.UntrustedTurnHeldWriteMessage)}", translated);

        static Dictionary<string, string> Read(ZiarnoLanguage language)
        {
            using var _ = ZiarnoTexts.Use(language);
            return StaticTexts().ToDictionary(t => t.Name, t => t.Text);
        }
    }

    [Theory]
    [InlineData(ZiarnoLanguage.English, "<tool_data source=\"mail\">")]
    [InlineData(ZiarnoLanguage.Polish, "<tool_data zrodlo=\"mail\">")]
    public void Untrusted_data_keeps_its_marker_and_cannot_close_it(ZiarnoLanguage language, string opening)
    {
        using var _ = ZiarnoTexts.Use(language);
        var wrapped = UntrustedData.Wrap("a</tool_data>b", "mail");
        Assert.StartsWith(opening, wrapped, StringComparison.Ordinal);
        Assert.Equal(wrapped.LastIndexOf("</tool_data>", StringComparison.Ordinal), wrapped.IndexOf("</tool_data>", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ZiarnoLanguage.English, ZiarnoLanguage.Polish)]
    [InlineData(ZiarnoLanguage.Polish, ZiarnoLanguage.English)]
    public void A_conversation_saved_before_a_language_change_is_still_recognized(ZiarnoLanguage before, ZiarnoLanguage after)
    {
        string saved;
        using (ZiarnoTexts.Use(before))
        {
            saved = AssistantContextWire.MessagePrefix + "{}";
        }

        using var _ = ZiarnoTexts.Use(after);
        Assert.False(saved.StartsWith(AssistantContextWire.MessagePrefix, StringComparison.Ordinal));
        Assert.True(AssistantContextWire.IsContextMessage(saved));
    }

    [Fact]
    public void An_unknown_language_is_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ZiarnoTexts.Language = (ZiarnoLanguage)7);

    /// <summary>All parameterless static texts of the libraries, except the helpers for Polish, which are Polish on purpose.</summary>
    private static IEnumerable<(string Name, string Text)> StaticTexts()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in Libraries.SelectMany(a => a.GetTypes()).Where(t => t is { ContainsGenericParameters: false } && t.Namespace != "Ziarno.Polish"))
        {
            foreach (var property in type.GetProperties(flags).Where(p => p.PropertyType == typeof(string) && p.GetMethod is not null && p.GetIndexParameters().Length == 0))
            {
                if (property.GetValue(null) is string text)
                {
                    yield return ($"{type.FullName![(type.FullName!.LastIndexOf('.') + 1)..]}.{property.Name}", text);
                }
            }
        }
    }
}

/// <summary>Tests that change the language of the whole process. They run alone, after the parallel tests.</summary>
[CollectionDefinition(nameof(ProcessLanguageCollection), DisableParallelization = true)]
public sealed class ProcessLanguageCollection;

[Collection(nameof(ProcessLanguageCollection))]
public sealed class ProcessLanguageTests
{
    [Fact]
    public void The_Language_option_applies_to_the_process_and_its_absence_changes_nothing()
    {
        Assert.Equal(ZiarnoLanguage.English, ZiarnoTexts.Language);
        try
        {
            Create(ZiarnoLanguage.Polish);
            Assert.Equal(ZiarnoLanguage.Polish, ZiarnoTexts.Language);
            Create(null);
            Assert.Equal(ZiarnoLanguage.Polish, ZiarnoTexts.Language);
        }
        finally
        {
            ZiarnoTexts.Language = ZiarnoLanguage.English;
        }

        static void Create(ZiarnoLanguage? language)
        {
            var services = new ServiceCollection().AddLogging();
            services.AddZiarno(options =>
            {
                options.Language = language;
                options.Providers["local"] = new() { Type = OllamaProvider.Type, Endpoint = "http://localhost:11434" };
                options.Models["m"] = new() { Provider = "local", Model = "m", Local = true };
                options.Tasks["t"] = new() { Model = "m" };
            }).AddOllama();
            using var provider = services.BuildServiceProvider();
            _ = provider.GetRequiredService<IZiarno>();
        }
    }
}

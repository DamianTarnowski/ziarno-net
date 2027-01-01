using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>Startup warning about a model that the provider will soon shut down.</summary>
public sealed class ModelRetirementsTests
{
    private static ZiarnoOptions Options(string model, string type = OpenAIProvider.OpenAIType, bool local = false) => new()
    {
        Providers = { ["p"] = new() { Type = type } },
        Models = { ["speech"] = new() { Provider = "p", Model = model, Local = local } },
    };

    private static DateTimeOffset Day(int year, int month, int day) => new(year, month, day, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Before_the_date_days_left_and_a_successor_and_after_it_a_different_text()
    {
        var before = Assert.Single(ModelRetirements.Warnings(Options("gpt-4o-mini-tts-2025-12-15"), Day(2026, 12, 22)));
        Assert.Contains("2027-01-06 (days left: 15)", before, StringComparison.Ordinal);
        Assert.Contains("gemini-3.8-flash-lite-tts", before, StringComparison.Ordinal);
        Assert.Contains("shut it down on 2027-01-06", Assert.Single(ModelRetirements.Warnings(Options("gpt-4o-mini-tts"), Day(2027, 1, 6))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", "OpenAI", false)]
    [InlineData("gpt-realtime-2.1", "OpenAI", false)]
    [InlineData("gemini-3.6-flash", "GeminiApi", false)]
    [InlineData("whisper-1", "OpenAI", true)]
    public void No_warning_when_the_model_stays_or_is_local(string model, string type, bool local) =>
        Assert.Empty(ModelRetirements.Warnings(Options(model, type, local), Day(2026, 12, 22)));

    [Theory]
    [InlineData("gpt-audio-mini", "OpenAI", "2027-01-20")]
    [InlineData("gpt-5-2025-08-07", "OpenAI", "2026-12-11")]
    [InlineData("gpt-image-1.5-2025-12-16", "OpenAI", "2026-12-01")]
    [InlineData("gemini-live-2.5-flash-native-audio", "Vertex", "2027-03-31")]
    [InlineData("multimodalembedding@001", "Vertex", "2027-04-01")]
    [InlineData("gemini-2.5-flash-native-audio-preview-12-2025", "GeminiApi", "2027-03-31")]
    [InlineData("gemini-4-argon", "GeminiApi", "2026-12-15")]
    public void Dates_read_on_December_31(string model, string type, string date) =>
        Assert.Contains(date, Assert.Single(ModelRetirements.Warnings(Options(model, type), Day(2027, 1, 2))), StringComparison.Ordinal);

    [Theory]
    [InlineData("gpt-4o-audio", "gpt-audio-1.5")]
    [InlineData("gpt-4o-mini-audio", "gpt-audio-1.5")]
    [InlineData("gpt-4o-realtime", "gpt-realtime-2.1")]
    [InlineData("gpt-4o-mini-realtime", "gpt-realtime-2.1-mini")]
    public void OpenAI_voice_alias_warnings_name_the_correct_successor(string model, string successor)
    {
        var date = Day(2027, 1, 20);
        var options = Options(model);
        Assert.Empty(ModelRetirements.Warnings(options, date.AddDays(-91)));
        var warning = Assert.Single(ModelRetirements.Warnings(options, date.AddDays(-90)));
        Assert.Contains($"({model})", warning, StringComparison.Ordinal);
        Assert.Contains("2027-01-20 (days left: 90)", warning, StringComparison.Ordinal);
        Assert.EndsWith($"Successor: {successor}.", warning, StringComparison.Ordinal);

        // Azure and older preview models have separate retirement schedules.
        ZiarnoOptions[] separateSchedules =
        [
            Options(model, OpenAIProvider.AzureType),
            Options($"{model}-preview"),
            Options($"{model}-preview-2024-12-17"),
        ];
        foreach (var other in separateSchedules)
        {
            Assert.DoesNotContain(ModelRetirements.Warnings(other, date), message => message.Contains("2027-01-20", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("claude-opus-4-6", "Anthropic")]   // "not sooner than" is not a shutdown date
    [InlineData("gemini-3.5-flash", "Vertex")]
    [InlineData("gpt-5.4", "OpenAI")]
    [InlineData("gpt-5.1", "AzureOpenAI")]
    public void No_warning_without_a_near_date_from_the_provider(string model, string type) =>
        Assert.Empty(ModelRetirements.Warnings(Options(model, type), Day(2027, 1, 20)));

    [Fact]
    public void Only_90_days_before_the_date_and_none_after_a_replacement_in_RetiredModels()
    {
        Assert.Empty(ModelRetirements.Warnings(Options("gemini-3.6-flash", "Vertex"), Day(2026, 10, 1)));
        var options = Options("gemini-3.6-flash", "Vertex");
        Assert.Single(ModelRetirements.Warnings(options, Day(2026, 12, 22)));
        options.RetiredModels["gemini-3.6-flash"] = "gemini-3.8-flash";
        Assert.Empty(ModelRetirements.Warnings(options, Day(2026, 12, 22)));
    }
}

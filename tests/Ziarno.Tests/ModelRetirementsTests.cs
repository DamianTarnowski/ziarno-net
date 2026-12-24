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

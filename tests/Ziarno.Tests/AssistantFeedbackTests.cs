using System.Text.Json;
using Ziarno.Assistant;

namespace Ziarno.Tests;

/// <summary>The feedback envelope keeps the person's words and the backend identifier; it does not pretend to be a save or an LLM test.</summary>
public sealed class AssistantFeedbackTests
{
    [Fact]
    public void Original_is_not_trimmed_or_replaced_by_the_summary_and_survives_source_generation()
    {
        const string original = "  Zgłoś błąd: przycisk Zapisz\nnie reaguje za pierwszym razem.  ";
        const string summary = "Przycisk czasami nie zapisuje.";
        var feedback = new AssistantFeedback("backend-command-1", "bug", original, summary, AssistantContextTests.Snapshot());
        var json = JsonSerializer.Serialize(feedback, AssistantJsonContext.Wire.AssistantFeedback);
        var restored = JsonSerializer.Deserialize(json, AssistantJsonContext.Wire.AssistantFeedback)!;
        Assert.Equal(original, restored.OriginalMessage);
        Assert.Equal(summary, restored.ModelSummary);
        Assert.Equal("backend-command-1", restored.Id);
        Assert.Equal("bug", restored.Kind);
        Assert.Equal(feedback.Context.ToChatMessage().Text, restored.Context.ToChatMessage().Text);
        Assert.Null(new AssistantFeedback(feedback.Id, "bug", original, null, feedback.Context).ModelSummary);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("id\0")]
    public void Empty_and_invalid_values_do_not_become_feedback(string value)
    {
        var snapshot = AssistantContextTests.Snapshot();
        Assert.ThrowsAny<ArgumentException>(() => new AssistantFeedback(value, "bug", "tekst", null, snapshot));
        Assert.ThrowsAny<ArgumentException>(() => new AssistantFeedback("id", value, "tekst", null, snapshot));
        Assert.ThrowsAny<ArgumentException>(() => new AssistantFeedback("id", "bug", value, null, snapshot));
        Assert.ThrowsAny<ArgumentException>(() => new AssistantFeedback("id", "bug", "tekst", value, snapshot));
    }

    [Fact]
    public void Feedback_has_explicit_limits_and_does_not_generate_its_own_ID()
    {
        var snapshot = AssistantContextTests.Snapshot();
        var original = new string('x', AssistantFeedback.MaxOriginalMessageChars);
        var summary = new string('s', AssistantFeedback.MaxModelSummaryChars);
        _ = new AssistantFeedback(new string('i', 128), new string('k', 64), original, summary, snapshot);
        Assert.Throws<ArgumentException>(() => new AssistantFeedback(new string('i', 129), "bug", "tekst", null, snapshot));
        Assert.Throws<ArgumentException>(() => new AssistantFeedback("id", new string('k', 65), "tekst", null, snapshot));
        Assert.Throws<ArgumentException>(() => new AssistantFeedback("id", "bug", original + "x", null, snapshot));
        Assert.Throws<ArgumentException>(() => new AssistantFeedback("id", "bug", "tekst", summary + "x", snapshot));
        Assert.Throws<ArgumentNullException>(() => new AssistantFeedback("id", "bug", "tekst", null, null!));
    }
}

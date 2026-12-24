using System.Text;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// A tool call in a stream is published only with the end of the response: until then nobody knows whether the output limit cut the
/// response off, and a caller with its own loop could already have run the call. Text and reasoning still flow immediately.
/// </summary>
public sealed class StreamedToolCallTimingTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static async Task<List<string>> EventsAsync(string sse)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        List<string> events = [];
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "provider", "model", TestContext.Current.CancellationToken))
        {
            events.Add(data);
        }

        return events;
    }

    private static IEnumerable<FunctionCallContent> Calls(IEnumerable<ChatResponseUpdate> updates) =>
        updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>();

    [Fact]
    public async Task Gemini_call_waits_for_the_finish_reason()
    {
        var recorded = Fixture("gemini-function-call.sse");
        var state = new GeminiStreamState("vertex", "gemini-3.8-flash");
        var updates = (await EventsAsync(recorded)).SelectMany(state.Apply).ToList();

        Assert.Empty(Calls(updates));
        var last = state.Complete();
        Assert.Single(Calls([last]));
        Assert.Equal(ChatFinishReason.ToolCalls, last.FinishReason);

        // The recording with the finish reason changed to the output limit.
        var cut = recorded.Replace("\"STOP\"", "\"MAX_TOKENS\"", StringComparison.Ordinal);
        Assert.NotEqual(recorded, cut);
        var truncated = new GeminiStreamState("vertex", "gemini-3.8-flash");
        Assert.Empty(Calls((await EventsAsync(cut)).SelectMany(truncated.Apply).ToList()));
        Assert.Equal(LlmErrorKind.OutputTruncated, Assert.Throws<LlmException>(truncated.Complete).Kind);
    }

    [Theory]
    [InlineData("MAX_TOKENS", LlmErrorKind.OutputTruncated)]
    [InlineData("TOO_MANY_TOOL_CALLS", LlmErrorKind.ServerError)]
    [InlineData("OTHER", LlmErrorKind.ServerError)]
    [InlineData("SAFETY", null)]
    public async Task Later_Gemini_finish_reason_does_not_undo_an_unsuccessful_one(string reason, LlmErrorKind? expected)
    {
        // The recorded chunk with the finish reason, sent twice: first with the unsuccessful one, then as recorded.
        var events = await EventsAsync(Fixture("gemini-function-call.sse"));
        events.Insert(events.Count - 1, events[^1].Replace("\"STOP\"", $"\"{reason}\"", StringComparison.Ordinal));
        var state = new GeminiStreamState("vertex", "gemini-3.8-flash");
        Assert.Empty(Calls(events.SelectMany(state.Apply).ToList()));

        if (expected is null)
        {
            var last = state.Complete();
            Assert.Equal(ChatFinishReason.ContentFilter, last.FinishReason);
            Assert.All(Calls([last]), c => Assert.True(c.InformationalOnly));
            return;
        }

        var error = Assert.Throws<LlmException>(state.Complete);
        Assert.Equal(expected, error.Kind);
        Assert.Equal(512, Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]).OutputTokenCount);
    }

    [Theory]
    [InlineData("STOP")]
    [InlineData("")]
    [InlineData("FINISH_REASON_UNSPECIFIED")]
    public async Task Gemini_chunk_that_gives_no_reason_or_the_same_one_leaves_the_call(string reason)
    {
        var events = await EventsAsync(Fixture("gemini-function-call.sse"));
        events.Insert(events.Count - 1, events[^1].Replace("\"STOP\"", $"\"{reason}\"", StringComparison.Ordinal));
        var state = new GeminiStreamState("vertex", "gemini-3.8-flash");
        _ = events.SelectMany(state.Apply).ToList();

        Assert.False(Assert.Single(Calls([state.Complete()])).InformationalOnly);
    }

    [Theory]
    [InlineData("tool_use", 1)]
    [InlineData("refusal", 1)]
    [InlineData("max_tokens", 0)]
    [InlineData("model_context_window_exceeded", 0)]
    public async Task Anthropic_call_waits_for_the_stop_reason(string stopReason, int published)
    {
        // The recording with the stop reason changed; the block of the call is complete.
        var events = await EventsAsync(Fixture("anthropic-thinking-tool.sse")
            .Replace("\"stop_reason\":\"tool_use\"", $"\"stop_reason\":\"{stopReason}\"", StringComparison.Ordinal));
        var state = new AnthropicStreamState("anthropic", "claude-haiku-5-5", () => "m1");
        List<ChatResponseUpdate> early = [], final = [];
        foreach (var data in events)
        {
            var updates = state.Apply(data).ToList();
            (state.Completed ? final : early).AddRange(updates);
        }

        Assert.Equal(stopReason, state.Segment.StopReason);
        Assert.NotEmpty(early.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.Empty(Calls(early));
        Assert.Equal(published, Calls(final).Count());
    }
}

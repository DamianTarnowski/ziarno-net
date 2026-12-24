using Microsoft.Extensions.AI;
using Ziarno.Google;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>
/// Usage that a stream reports in several events: a counter reported again wins, and one that is missing later keeps its earlier value. The
/// events contain the documented counters and nothing else.
/// </summary>
public sealed class StreamedUsageMergeTests
{
    private static UsageDetails? Billed(Exception error) => error.Data["ziarno.chat.billed_usage"] as UsageDetails;

    [Fact]
    public void Chat_completions_error_with_empty_usage_keeps_the_usage_reported_earlier()
    {
        var state = new ChatCompletionsStreamState("main", "test-model");
        state.Apply("""{"choices":[],"usage":{"prompt_tokens":100,"completion_tokens":10,"total_tokens":110,"prompt_tokens_details":{"cached_tokens":40,"cache_write_tokens":5},"completion_tokens_details":{"reasoning_tokens":4},"cost":0.0123}}""");

        var error = Assert.Throws<LlmException>(() =>
            state.Apply("""{"error":{"code":502,"message":"Provider disconnected"},"usage":{}}"""));

        foreach (var usage in new[] { Billed(error), state.Received })
        {
            Assert.NotNull(usage);
            Assert.Equal((100L, 10L, 110L), (usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount));
            Assert.Equal((40L, 4L), (usage.CachedInputTokenCount, usage.ReasoningTokenCount));
            Assert.Equal(5, usage.AdditionalCounts![ZiarnoKeys.CacheWriteTokens]);
            Assert.Equal(12_300_000, usage.AdditionalCounts[ZiarnoKeys.ProviderCostNanos]);
        }
    }

    [Fact]
    public void Chat_completions_later_counter_wins_and_a_missing_one_stays()
    {
        var state = new ChatCompletionsStreamState("main", "test-model");
        state.Apply("""{"choices":[],"usage":{"prompt_tokens":100,"completion_tokens":10,"cost":0.01}}""");
        state.Apply("""{"choices":[],"usage":{"completion_tokens":30,"cost":0.02}}""");

        var usage = state.Received!;
        Assert.Equal((100L, 30L), (usage.InputTokenCount, usage.OutputTokenCount));
        Assert.Equal(20_000_000, usage.AdditionalCounts![ZiarnoKeys.ProviderCostNanos]);
    }

    [Theory, InlineData("{}"), InlineData("""{"promptTokenCount":null}"""), InlineData("""{"trafficType":"ON_DEMAND"}""")]
    public void Gemini_error_with_usage_without_counters_keeps_the_usage_reported_earlier(string last)
    {
        var state = new GeminiStreamState("vertex", "test-model");
        _ = state.Apply("""{"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":10,"thoughtsTokenCount":20,"cachedContentTokenCount":40,"totalTokenCount":130}}""");

        var error = Assert.Throws<LlmException>(() =>
            state.Apply("""{"error":{"code":503,"message":"Overloaded","status":"UNAVAILABLE"},"usageMetadata":""" + last + "}"));

        foreach (var usage in new[] { Billed(error), state.Received })
        {
            Assert.NotNull(usage);
            Assert.Equal((100L, 30L, 130L), (usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount));
            Assert.Equal((40L, 20L), (usage.CachedInputTokenCount, usage.ReasoningTokenCount));
        }
    }

    [Fact]
    public void Gemini_later_counter_wins_and_a_missing_one_stays()
    {
        var state = new GeminiStreamState("vertex", "test-model");
        _ = state.Apply("""{"usageMetadata":{"promptTokenCount":100,"thoughtsTokenCount":20,"totalTokenCount":120}}""");
        _ = state.Apply("""{"usageMetadata":{"candidatesTokenCount":50,"totalTokenCount":170}}""");

        var usage = state.Received!;
        Assert.Equal((100L, 70L, 170L), (usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount));
        Assert.Equal(20, usage.ReasoningTokenCount);
    }

    [Theory]
    [InlineData("""{"promptTokenCount":100,"totalTokenCount":600}""", 100L)]
    [InlineData("""{"totalTokenCount":600}""", null)]
    public void Gemini_total_is_kept_as_the_provider_sent_it(string usage, long? input)
    {
        var state = new GeminiStreamState("vertex", "test-model");
        _ = state.Apply("""{"candidates":[{"content":{"parts":[{"text":"x"}]}}],"usageMetadata":""" + usage + "}");

        Assert.Equal((input, null, 600L), (state.Received!.InputTokenCount, state.Received.OutputTokenCount, state.Received.TotalTokenCount));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":100,"total_tokens":600}""", 100L)]
    [InlineData("""{"total_tokens":600}""", null)]
    public void Chat_completions_total_is_kept_as_the_provider_sent_it(string usage, long? input)
    {
        var state = new ChatCompletionsStreamState("main", "test-model");
        state.Apply("""{"choices":[{"index":0,"delta":{"content":"x"}}],"usage":""" + usage + "}");

        Assert.Equal((input, null, 600L), (state.Received!.InputTokenCount, state.Received.OutputTokenCount, state.Received.TotalTokenCount));
    }
}

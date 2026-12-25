using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Money of an answer that the provider generated and Ziarno did not accept: every attempt is counted exactly once, a stream that breaks keeps
/// the usage it received, and a malformed part does not lose the reported usage. The answers are recordings with the changes named in the test.
/// </summary>
public sealed class RejectedAnswerCostTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Malformed_anthropic_blocks_keep_the_reported_usage(int block)
    {
        var root = JsonNode.Parse(Fixture("anthropic-thinking-tool.json"))!;
        root["content"]![block] = null;
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = ProviderUsageFixture.Host(server, "Anthropic", budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ProviderUsageFixture.Call(host, stream: false));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((719L, 300L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(0.001019m, record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData("choice")]
    [InlineData("tool")]
    [InlineData("message")]
    public async Task Malformed_completions_fields_keep_the_reported_usage(string field)
    {
        var root = JsonNode.Parse(Fixture("chat-completions/ollama-v1-tool-call.json"))!;
        switch (field)
        {
            case "choice": root["choices"]![0] = null; break;
            case "tool": root["choices"]![0]!["message"]!["tool_calls"]![0] = null; break;
            case "message": root["choices"]![0]!["message"] = 1; break;
        }
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, OpenAICompatibleProvider.Type);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: false));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Single(server.Requests);
        AssertSettled(scope, budget, 277, 18);
    }

    [Theory]
    [InlineData("timestamp")]
    [InlineData("output")]
    [InlineData("part")]
    public async Task Malformed_responses_fields_keep_the_reported_usage(string field)
    {
        var root = JsonNode.Parse(Fixture("responses-cache-write.json"))!;
        switch (field)
        {
            case "timestamp": root["created_at"] = long.MaxValue; break;
            case "output": root["output"]![0] = null; break;
            case "part": root["output"]![0]!["content"]![0] = null; break;
        }
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: false));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((5175L, 15L, 5172L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.CacheWriteInputTokens, record.TokenSource));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(5175, 0, 15, 5172), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static string[] Events(string name) =>
        Fixture(name).Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// The recorded stream of a tool call (203 input, 22 + 490 output tokens in its last chunk), optionally after a recorded chunk of text and
    /// with the finish reason changed or removed.
    /// </summary>
    private static FaultyReply GeminiCall(string? finish, bool textFirst, int? breakAfter = null)
    {
        var events = Events("gemini-function-call.sse");
        var last = JsonNode.Parse(events[^1]["data: ".Length..])!;
        var candidate = last["candidates"]![0]!.AsObject();
        candidate.Remove("finishReason");
        if (finish is not null)
        {
            candidate["finishReason"] = finish;
        }

        events[^1] = "data: " + last.ToJsonString();
        string[] all = textFirst ? [Events("gemini-text-after-tools.sse")[0], .. events] : events;
        return FaultyReply.Stream(string.Join("\n\n", all) + "\n\n", breakAfter: breakAfter is null ? null : all.Length);
    }

    private static ServiceProvider Host(FaultyProvider server, ILlmBudget budget, string type = GoogleProvider.GeminiApiType, int retries = 0)
    {
        var gemini = type == GoogleProvider.GeminiApiType;
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = retries;
            options.Retry.BaseDelayMs = 1;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["p"] = new() { Type = type, ApiKey = "offline-fixture", Endpoint = server.Url + (gemini ? "v1beta" : "v1") };
            options.Models["model"] = new() { Provider = "p", Model = "gemini-3.8-flash", MaxOutputTokens = 128, Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
            if (!gemini) return;
            options.Speech.SpeechToText["notes"] = new() { Model = "model" };
            options.Speech.TextToSpeech["voice"] = new() { Model = "model", Voice = "Kore" };
            options.Images.Tasks["picture"] = new() { Model = "model" };
        }).AddGoogle().AddOpenAI();
        services.AddSingleton(budget);
        return services.BuildServiceProvider();
    }

    private static void AssertSettled(UsageScope scope, ChatUsageBudget budget, long input, long output)
    {
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((input, output, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(input, 0, output), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData("TOO_MANY_TOOL_CALLS", true)]
    [InlineData("TOO_MANY_TOOL_CALLS", false)]
    [InlineData("OTHER", true)]
    public async Task A_rejected_stream_is_charged_once_whatever_its_finish_reason(string finish, bool textFirst)
    {
        await using var server = new FaultyProvider(GeminiCall(finish, textFirst));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));

        Assert.Equal(finish, error.ProviderCode);
        AssertSettled(scope, budget, 203, 512);
    }

    /// <summary>The provider reported the usage before the stream ended without a finish reason, or before the connection broke.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_stream_without_a_finish_reason_keeps_the_usage_it_received(bool textFirst, bool dropped)
    {
        await using var server = new FaultyProvider(GeminiCall(finish: null, textFirst, breakAfter: dropped ? 1 : null));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));

        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Empty(error.Data);
        AssertSettled(scope, budget, 203, 512);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("TOO_MANY_TOOL_CALLS")]
    public async Task A_retry_adds_the_usage_of_the_stream_it_replaces(string? finish)
    {
        await using var server = new FaultyProvider(GeminiCall(finish, textFirst: false), FaultyReply.Stream(Fixture("gemini-text-after-tools.sse")));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, retries: 1);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ChatUsageFixture.Call(host, streaming: true);

        var record = Assert.Single(scope.Records);
        Assert.Equal(("chat", 203L + 829, 512L + 237), (record.Operation, record.InputTokens, record.OutputTokens));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>The second attempt breaks after some text and without usage: it is estimated, once, next to the usage of the first one.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("TOO_MANY_TOOL_CALLS")]
    public async Task An_interrupted_retry_is_estimated_next_to_the_usage_of_the_first_attempt(string? finish)
    {
        var interrupted = FaultyReply.Stream(Fixture("gemini-text-after-tools.sse"), breakAfter: 2, then: StreamEnd.End);

        var alone = await SettledAsync(interrupted);
        var both = await SettledAsync(GeminiCall(finish, textFirst: false), interrupted);

        Assert.True(alone > 0);
        Assert.Equal(alone + ChatUsageFixture.Pricing().Calculate(203, 0, 512), both);

        async Task<decimal> SettledAsync(params FaultyReply[] replies)
        {
            await using var server = new FaultyProvider(replies);
            var budget = new ChatUsageBudget();
            await using var host = Host(server, budget, retries: replies.Length - 1);
            using var payer = LlmBudget.For(new("company-a"));
            await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));
            return Assert.Single(budget.Settled);
        }
    }

    [Fact]
    public async Task A_compatible_server_that_ends_the_stream_without_a_finish_reason_keeps_the_usage()
    {
        // The recording with every finish reason removed; its last chunk reports 565 input and 40 output tokens.
        var body = Fixture("chat-completions/openrouter-haiku-truncated-tool.sse").Replace("\"finish_reason\":\"length\"", "\"finish_reason\":null", StringComparison.Ordinal);
        Assert.DoesNotContain("\"finish_reason\":\"", body, StringComparison.Ordinal);
        await using var server = new FaultyProvider(FaultyReply.Stream(body));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, OpenAICompatibleProvider.Type);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));

        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        AssertSettled(scope, budget, 565, 40);
    }

    /// <summary>
    /// One event with an error and usage, put together from recordings: the usage of a recorded answer next to a recorded error object, a blocked
    /// prompt instead of the candidate, or a failed response that gives no error.
    /// </summary>
    [Theory]
    [InlineData("OpenAICompatible", true, 565, 40)]
    [InlineData("OpenAICompatible", false, 565, 40)]
    [InlineData("OpenAICompatible without choices", false, 565, 40)]
    [InlineData("GeminiApi", true, 401, 84)]
    [InlineData("GeminiApi", false, 401, 84)]
    [InlineData("GeminiApi error", true, 401, 84)]
    [InlineData("OpenAI", true, 0, 0)]
    [InlineData("OpenAI error", true, 0, 0)]
    [InlineData("OpenAI gateway", true, 0, 0)]
    public async Task Usage_in_the_event_of_an_error_is_charged(string kind, bool streaming, long input, long output)
    {
        var type = kind.Split(' ')[0];
        var error = JsonNode.Parse(Fixture("chat-completions/openrouter-error-invalid-model.json"))!["error"]!;
        JsonNode reply;
        if (type == "OpenAI")
        {
            var completed = JsonNode.Parse(Events("responses-text-stream.sse")[^1].Split("data: ")[1])!;
            var usage = completed["response"]!["usage"]!;
            (input, output) = ((long)usage["input_tokens"]!, (long)usage["output_tokens"]!);
            if (kind == type)
            {
                completed["type"] = "response.failed";
                completed["response"]!.AsObject().Remove("status");
                reply = completed;
            }
            else
            {
                reply = new JsonObject { ["error"] = error.DeepClone(), ["usage"] = usage.DeepClone() };
                if (kind == "OpenAI error")
                {
                    reply["type"] = "error";
                }
            }
        }
        else if (type == "GeminiApi")
        {
            reply = JsonNode.Parse(Fixture("gemini-text-after-limit.json"))!;
            reply.AsObject().Remove("candidates");
            if (kind == type)
            {
                reply["promptFeedback"] = new JsonObject { ["blockReason"] = "SAFETY" };
            }
            else
            {
                reply["error"] = error.DeepClone();
            }
        }
        else
        {
            var last = Events("chat-completions/openrouter-haiku-truncated-tool.sse").Last(e => e.Contains("\"usage\":{", StringComparison.Ordinal));
            reply = new JsonObject { ["usage"] = JsonNode.Parse(last["data: ".Length..])!["usage"]!.DeepClone(), ["choices"] = new JsonArray() };
            if (kind == type)
            {
                reply["error"] = error.DeepClone();
            }
        }

        await using var server = new FaultyProvider(streaming ? FaultyReply.Stream($"data: {reply.ToJsonString()}\n\n") : FaultyReply.Body(reply.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, type);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.True(input > 0);
        AssertSettled(scope, budget, input, output);
    }

    /// <summary>What a stream has reported so far is known as soon as the caller gets the text of the same event.</summary>
    [Theory]
    [InlineData(84)]
    [InlineData(0)]
    public void Usage_that_came_with_text_is_known_before_the_end_of_the_stream(int output)
    {
        // A recorded answer as one event, and a recorded fragment of text with recorded usage added; only the output counters change.
        var gemini = JsonNode.Parse(Fixture("gemini-text-after-limit.json"))!;
        gemini["usageMetadata"]!["candidatesTokenCount"] = output;
        gemini["usageMetadata"]!["thoughtsTokenCount"] = 0;
        var chunk = JsonNode.Parse(Events("chat-completions/ollama-v1-text.sse")[0]["data: ".Length..])!;
        chunk["usage"] = new JsonObject { ["prompt_tokens"] = 27, ["completion_tokens"] = output };
        var google = new GeminiStreamState("p", "gemini-3.8-flash");
        var compatible = new ChatCompletionsStreamState("p", "gemma4:26b");

        Assert.NotEmpty(google.Apply(gemini.ToJsonString()).First().Text);
        Assert.NotEmpty(compatible.Apply(chunk.ToJsonString()).First().Text);

        Assert.Equal((401L, (long)output), (google.Received?.InputTokenCount, google.Received?.OutputTokenCount));
        Assert.Equal((27L, (long)output), (compatible.Received?.InputTokenCount, compatible.Received?.OutputTokenCount));
    }

    /// <summary>A recorded paid answer with a part that is not an object.</summary>
    [Theory]
    [InlineData("chat")]
    [InlineData("transcription")]
    [InlineData("speech")]
    [InlineData("image")]
    public async Task A_malformed_part_is_a_provider_error_that_keeps_the_reported_usage(string kind)
    {
        var (fixture, input, output) = kind switch
        {
            "speech" => ("speech/gemini-tts-single.json", 8L, 51L),
            "image" => ("images/gemini-generation-lite.json", 18L, 1120L),
            _ => ("gemini-text-after-limit.json", 401L, 84L),
        };
        var root = JsonNode.Parse(Fixture(fixture))!;
        root["candidates"]![0]!["content"]!["parts"] = new JsonArray((JsonNode?)null);
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();
        var ai = host.GetRequiredService<IZiarno>();

        var error = await Assert.ThrowsAsync<LlmException>(() => kind switch
        {
            "speech" => ai.TextToSpeech("voice").GetAudioAsync("Hello.", cancellationToken: Ct),
            "image" => ai.Images("picture").GenerateAsync(new ImageGenerationRequest("A lighthouse."), cancellationToken: Ct),
            "transcription" => ai.SpeechToText("notes").GetTextAsync(new MemoryStream(SpeechAudio.ToWav(new PcmAudio(new byte[4_800], 24_000))), cancellationToken: Ct),
            _ => (Task)ChatUsageFixture.Call(host, streaming: false),
        });

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        AssertSettled(scope, budget, input, output);
    }

    /// <summary>The recorded image with another finish reason: cut off or blocked, so it is not a result, but it was paid for.</summary>
    [Theory]
    [InlineData("MAX_TOKENS", LlmErrorKind.OutputTruncated)]
    [InlineData("IMAGE_SAFETY", LlmErrorKind.ContentFiltered)]
    [InlineData("IMAGE_OTHER", LlmErrorKind.ServerError)]
    [InlineData(null, null)]
    public async Task The_finish_reason_of_an_image_comes_before_its_content(string? finish, LlmErrorKind? expected)
    {
        var root = JsonNode.Parse(Fixture("images/gemini-generation-lite.json"))!;
        root["candidates"]![0]!["finishReason"] = finish;
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();
        var call = host.GetRequiredService<IZiarno>().Images("picture").GenerateAsync(new ImageGenerationRequest("A lighthouse."), cancellationToken: Ct);

        if (expected is null)
        {
            Assert.Single((await call).Contents.OfType<DataContent>());
            return;
        }

        var error = await Assert.ThrowsAsync<LlmException>(() => call);
        Assert.Equal((expected, finish), (error.Kind, error.ProviderCode));
        AssertSettled(scope, budget, 18, 1120);
    }
}

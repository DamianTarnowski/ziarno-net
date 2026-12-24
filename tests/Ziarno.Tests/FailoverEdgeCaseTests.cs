using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Failover and cost in cases that no provider reports as an ordinary error.</summary>
public sealed class FailoverEdgeCaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider Host(FaultyProvider main, FaultyProvider spare, Action<ZiarnoOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = "Anthropic", Endpoint = main.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            o.Providers["spare"] = new() { Type = "Anthropic", Endpoint = spare.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            o.Models["a"] = new() { Provider = "main", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Models["b"] = new() { Provider = "spare", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "a", Fallback = ["b"] };
            configure?.Invoke(o);
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    private static FaultyReply Answer(string text, string stop, bool streaming)
    {
        if (!streaming)
        {
            var content = text.Length == 0 ? "[]" : $$"""[{"type":"text","text":"{{text}}"}]""";
            return FaultyReply.Body($$$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":{{{content}}},"stop_reason":"{{{stop}}}","usage":{"input_tokens":1000,"output_tokens":5}}""");
        }

        List<string> events = ["""data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":1000,"output_tokens":1}}}"""];
        if (text.Length > 0)
        {
            events.Add("""data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""");
            events.Add($$$"""data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{{{text}}}"}}""");
            events.Add("""data: {"type":"content_block_stop","index":0}""");
        }

        events.Add($$$"""data: {"type":"message_delta","delta":{"stop_reason":"{{{stop}}}"},"usage":{"output_tokens":5}}""");
        events.Add("""data: {"type":"message_stop"}""");
        return FaultyReply.Stream(string.Join("\n\n", events) + "\n\n");
    }

    private static async Task<ChatResponse> AskAsync(IServiceProvider host, bool streaming, ChatOptions? options = null)
    {
        var chat = host.GetRequiredService<IZiarno>().Chat();
        return streaming
            ? await chat.GetStreamingResponseAsync("x", options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("x", options, Ct);
    }

    [Theory]
    [InlineData(false, true, "", "BACKUP")]
    [InlineData(true, true, "", "BACKUP")]
    [InlineData(false, false, "", "")]          // off by default
    [InlineData(true, false, "", "")]
    [InlineData(false, true, "partly", "partly")]   // answers of two models are not stitched together
    [InlineData(true, true, "partly", "partly")]
    public async Task Answer_blocked_before_any_text_goes_to_the_fallback_when_the_option_is_on(bool streaming, bool enabled, string partial, string expected)
    {
        await using var main = new FaultyProvider(Answer(partial, "refusal", streaming));
        await using var spare = new FaultyProvider(Answer("BACKUP", "end_turn", streaming));
        await using var host = Host(main, spare, o => o.Failover.OnContentFilter = enabled);
        using var usage = UsageScope.Begin();

        var response = await AskAsync(host, streaming);

        Assert.Equal(expected, response.Text);
        var blocked = usage.Records.Where(r => r.Operation == "abandoned").ToList();
        if (expected == "BACKUP")
        {
            var record = Assert.Single(blocked);
            Assert.Equal(("a", 1000L, false), (record.Model, record.InputTokens, record.Success));
            Assert.Equal(0.001025m, record.Cost);
            Assert.Equal("b", Assert.Single(usage.Records, r => r.Operation == "chat").Model);
        }
        else
        {
            Assert.Empty(blocked);
            Assert.Empty(spare.Requests);
        }
    }

    /// <summary>
    /// With the option on, an answer without text is held until its end. It is settled by then, so a caller that stops at its finish update must
    /// still leave one record of its cost.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finished_answer_without_text_has_one_record_also_when_the_caller_stops_at_its_end(bool stop)
    {
        await using var main = new FaultyProvider(Answer("", "end_turn", streaming: true));
        await using var spare = new FaultyProvider(FaultyReply.ServerError(500));
        await using var host = Host(main, spare, o => o.Failover.OnContentFilter = true);
        using var usage = UsageScope.Begin();
        var finished = false;

        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct))
        {
            finished |= update.FinishReason is not null;
            if (stop && finished)
            {
                break;
            }
        }

        Assert.True(finished);
        var record = Assert.Single(usage.Records);
        Assert.Equal((stop ? "abandoned" : "chat", !stop, "a", 1000L, 5L), (record.Operation, record.Success, record.Model, record.InputTokens, record.OutputTokens));
        Assert.Equal(0.001025m, record.Cost);
        Assert.Empty(spare.Requests);
    }

    /// <summary>The second request of a paused turn does not say what it used: it gets an estimate, and the first one keeps its exact cost.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Continued_turn_with_a_request_without_usage_is_not_free(bool reported)
    {
        static FaultyReply Reply(string stop, string usage) => FaultyReply.Body(
            $$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"text","text":"part"}],"stop_reason":"{{stop}}"{{usage}}}""");
        const string Usage = ""","usage":{"input_tokens":1000,"output_tokens":5}""";
        await using var main = new FaultyProvider(Reply("pause_turn", Usage), Reply("end_turn", reported ? Usage : ""));
        await using var spare = new FaultyProvider(FaultyReply.ServerError(500));
        await using var host = Host(main, spare);
        using var usage = UsageScope.Begin();

        var response = await AskAsync(host, streaming: false, new ChatOptions { MaxOutputTokens = 100 });

        Assert.Equal(2, main.Requests.Count);
        var record = Assert.Single(usage.Records);
        Assert.Equal(record.Cost, response.GetCost());
        if (reported)
        {
            Assert.Equal((0.00205m, UsageTokenSource.Provider), (record.Cost, record.TokenSource));
        }
        else
        {
            Assert.InRange(record.Cost!.Value, 0.001_525m, 0.001_7m);   // 100 reserved output tokens and a few of the question
            Assert.Equal((105L, UsageTokenSource.Mixed), (record.OutputTokens, record.TokenSource));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Round_that_was_cancelled_before_it_was_sent_costs_nothing(bool streaming)
    {
        await using var main = new FaultyProvider(streaming
            ? FaultyReply.Stream(ProviderUsageFixture.Read("anthropic-thinking-tool.sse"))
            : FaultyReply.Body("""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"tool_use","id":"toolu_1","name":"otworz_skrzynke","input":{}}],"stop_reason":"tool_use","usage":{"input_tokens":10,"output_tokens":5}}"""));
        await using var spare = new FaultyProvider(FaultyReply.ServerError(500));
        await using var host = Host(main, spare);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var usage = UsageScope.Begin();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => { stop.Cancel(); return "ok"; }, "otworz_skrzynke")] };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (streaming) await chat.GetStreamingResponseAsync("x", options, stop.Token).ToChatResponseAsync(stop.Token);
            else await chat.GetResponseAsync("x", options, stop.Token);
        });

        Assert.Single(main.Requests);
        Assert.Empty(spare.Requests);
        Assert.Equal("chat", Assert.Single(usage.Records).Operation);
    }

    [Fact]
    public async Task Slow_reader_does_not_use_up_the_time_of_the_model()
    {
        var text = string.Join("\n\n", Enumerable.Range(0, 400).Select(i => $$$"""data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{{{new string('a', 200)}}}"}}"""));
        var stream = """data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":10,"output_tokens":1}}}""" + "\n\n"
            + """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""" + "\n\n" + text + "\n\n"
            + """data: {"type":"content_block_stop","index":0}""" + "\n\n" + """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}""" + "\n\n"
            + """data: {"type":"message_stop"}""" + "\n\n";
        await using var main = new FaultyProvider(FaultyReply.Stream(stream));
        await using var spare = new FaultyProvider(FaultyReply.ServerError(500));
        await using var host = Host(main, spare, o => o.Tasks["default"].RoundTimeoutSeconds = 1);
        var length = 0;

        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("x", cancellationToken: Ct))
        {
            length += update.Text.Length;
            await Task.Delay(5, Ct);
        }

        Assert.Equal(80_000, length);
    }

    [Fact]
    public void Failover_settings_without_sense_stop_the_start()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "Anthropic", ApiKey = "offline-fixture" };
            o.Models["a"] = new() { Provider = "p", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "a" };
            o.Failover.BreakAfterFailures = 0;
            o.Failover.BreakSeconds = -1;
            o.Failover.HedgeAfterSeconds = -1;
        }).AddAnthropic();
        using var host = services.BuildServiceProvider();

        var error = Assert.ThrowsAny<Exception>(() => host.GetRequiredService<IZiarno>());

        Assert.Contains("Failover:BreakAfterFailures", error.Message, StringComparison.Ordinal);
        Assert.Contains("Failover:BreakSeconds", error.Message, StringComparison.Ordinal);
        Assert.Contains("Failover:HedgeAfterSeconds", error.Message, StringComparison.Ordinal);
    }
}

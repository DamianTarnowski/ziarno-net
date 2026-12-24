using Microsoft.Extensions.AI;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>Model circuit breaker (growing break, hard errors, readable state) and recognition of an empty turn after tools.</summary>
public sealed class HealthTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset Start = new(2026, 11, 4, 10, 0, 0, TimeSpan.Zero);

    private static LlmException Error(LlmErrorKind kind) => new(kind, kind.ToString());

    [Fact]
    public void Break_grows_after_each_failed_attempt_up_to_the_maximum_and_success_resets_it()
    {
        var clock = new Clock(Start);
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 2, BreakSeconds = 60, MaxBreakSeconds = 300 }, clock);

        health.Failure("flash", Error(LlmErrorKind.Unavailable));
        Assert.Equal(ModelState.Failing, health.Snapshot(["flash"])[0].State);
        health.Failure("flash", Error(LlmErrorKind.ServerError));
        var status = health.Snapshot(["flash"])[0];
        Assert.Equal(ModelState.Skipped, status.State);
        Assert.Equal(Start.AddSeconds(60), status.SkippedUntil);
        Assert.Equal(LlmErrorKind.ServerError, status.LastErrorKind);

        // An error during the break (the model is called because there is no fallback) does not extend it.
        clock.Now = Start.AddSeconds(30);
        health.Failure("flash", Error(LlmErrorKind.Unavailable));
        Assert.Equal(Start.AddSeconds(60), health.Snapshot(["flash"])[0].SkippedUntil);

        // After the break, one failed attempt: twice as long, then four times, then the maximum.
        var expected = new[] { 120, 240, 300, 300 };
        foreach (var seconds in expected)
        {
            clock.Now = health.Snapshot(["flash"])[0].SkippedUntil!.Value.AddSeconds(1);
            Assert.False(health.IsOpen("flash"));
            health.Failure("flash", Error(LlmErrorKind.Timeout));
            Assert.Equal(clock.Now.AddSeconds(seconds), health.Snapshot(["flash"])[0].SkippedUntil);
        }

        health.Success("flash");
        status = health.Snapshot(["flash"])[0];
        Assert.Equal(ModelState.Healthy, status.State);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Equal(clock.Now, status.LastSuccessAt);
        Assert.Equal(LlmErrorKind.Timeout, status.LastErrorKind);
    }

    /// <summary>The clock of the provider is behind, or the reset passed while the request was on its way: the limit still counts as a hard error.</summary>
    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    public void Quota_reset_in_the_past_still_opens_the_breaker(int resetAfterSeconds)
    {
        var clock = new Clock(Start);
        var health = new ModelHealth(new FailoverOptions { MaxBreakSeconds = 300 }, clock);

        health.Failure("flash", new LlmException(LlmErrorKind.QuotaExhausted, "daily limit") { QuotaResetAt = Start.AddSeconds(resetAfterSeconds) });

        Assert.Equal(Start.AddSeconds(300), health.Snapshot(["flash"])[0].SkippedUntil);
    }

    /// <summary>An account without money extends a break that an outage began; the task that stops on it must recognize it until the end.</summary>
    [Fact]
    public void Billing_failure_that_extends_a_break_is_remembered_for_the_whole_break()
    {
        var clock = new Clock(Start);
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 1, BreakSeconds = 60 }, clock);
        health.Failure("flash", Error(LlmErrorKind.Unavailable));
        Assert.Equal((true, false), health.OpenCircuit("flash"));
        var unpaid = new LlmException(LlmErrorKind.QuotaExhausted, "no credit") { QuotaResetAt = Start.AddHours(12), IsProviderBillingFailure = true };

        health.Failure("flash", unpaid);

        clock.Now = Start.AddHours(1);
        Assert.Equal((true, true), health.OpenCircuit("flash"));
    }

    [Fact]
    public void Hard_error_gives_the_longest_break_at_once_and_a_model_never_called_is_healthy()
    {
        var clock = new Clock(Start);
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 3, BreakSeconds = 60, MaxBreakSeconds = 900 }, clock);

        health.Failure("flash", new LlmException(LlmErrorKind.QuotaExhausted, "Vertex: BILLING_DISABLED " + new string('x', 400)));

        var statuses = health.Snapshot(["flash", "haiku"]);
        Assert.Equal(Start.AddSeconds(900), statuses[0].SkippedUntil);
        Assert.True(statuses[0].LastError!.Length <= 301);
        Assert.Equal(new ModelStatus("haiku", ModelState.Healthy, 0, null, null, null, null, null), statuses[1]);
    }

    [Fact]
    public void Extending_the_daily_limit_keeps_the_original_window_of_the_billing_refusal()
    {
        var clock = new Clock(Start);
        var health = new ModelHealth(new FailoverOptions { BreakSeconds = 60, MaxBreakSeconds = 300 }, clock);
        health.Failure("flash", new LlmException(LlmErrorKind.QuotaExhausted, "BILLING_DISABLED") { IsProviderBillingFailure = true });
        Assert.Equal((true, true), health.OpenCircuit("flash"));

        clock.Now = Start.AddMinutes(1);
        var dailyReset = Start.AddHours(1);
        health.Failure("flash", new LlmException(LlmErrorKind.QuotaExhausted, "PerDay") { QuotaResetAt = dailyReset });
        Assert.Equal(dailyReset, health.Snapshot(["flash"])[0].SkippedUntil);
        Assert.Equal((true, true), health.OpenCircuit("flash"));

        clock.Now = Start.AddSeconds(301);
        Assert.Equal((true, false), health.OpenCircuit("flash"));
    }

    [Fact]
    public void Embeddings_have_a_state_but_are_not_skipped()
    {
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 1, BreakSeconds = 60 }, new Clock(Start));

        health.Failure("embeddings:default", Error(LlmErrorKind.QuotaExhausted), breaker: false);
        health.Failure("embeddings:default", Error(LlmErrorKind.Unavailable), breaker: false);

        var status = health.Snapshot(["embeddings:default"])[0];
        Assert.Equal(ModelState.Failing, status.State);
        Assert.Equal(2, status.ConsecutiveFailures);
        Assert.Null(status.SkippedUntil);
        Assert.False(health.IsOpen("embeddings:default"));
    }

    [Fact]
    public void Empty_turn_after_tool_results()
    {
        List<ChatMessage> afterTools =
        [
            new(ChatRole.User, "Ile faktur?"),
            new(ChatRole.Assistant, [new FunctionCallContent("1", "lista_faktur")]),
            new(ChatRole.Tool, [new FunctionResultContent("1", "3 faktury")]),
        ];

        Assert.True(EmptyTurnChatClient.AfterToolResults(afterTools));
        Assert.False(EmptyTurnChatClient.AfterToolResults([new(ChatRole.User, "Ile faktur?")]));
        Assert.True(EmptyTurnChatClient.IsEmptyTurn([], ChatFinishReason.Stop));
        Assert.True(EmptyTurnChatClient.IsEmptyTurn([new TextContent("  \n"), new TextReasoningContent("liczę faktury")], null));
        Assert.False(EmptyTurnChatClient.IsEmptyTurn([new TextContent("Masz 3 faktury.")], ChatFinishReason.Stop));
        Assert.False(EmptyTurnChatClient.IsEmptyTurn([new FunctionCallContent("2", "lista_faktur")], ChatFinishReason.ToolCalls));
        Assert.False(EmptyTurnChatClient.IsEmptyTurn([new DataContent(new byte[] { 1 }, "image/png")], ChatFinishReason.Stop));

        // Truncation by the limit and the content filter are signals for the application, not a reason to nudge.
        Assert.False(EmptyTurnChatClient.IsEmptyTurn([], ChatFinishReason.Length));
        Assert.False(EmptyTurnChatClient.IsEmptyTurn([], ChatFinishReason.ContentFilter));
    }

    /// <summary>The circuit breaker is shared by the process: the content of one user must not take the model away from the others.</summary>
    [Fact]
    public void Content_filter_does_not_open_the_shared_circuit_breaker()
    {
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 3, BreakSeconds = 60, OnContentFilter = true }, new Clock(Start));

        for (var i = 0; i < 3; i++)
        {
            health.Failure("flash", Error(LlmErrorKind.ContentFiltered));
        }

        Assert.False(health.IsOpen("flash"));
        Assert.Equal(0, health.Snapshot(["flash"])[0].ConsecutiveFailures);
    }
}

using Microsoft.Extensions.DependencyInjection;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>429, 5xx and a broken connection are retried once, not three times, while a healthy fallback model is waiting.</summary>
public sealed class FastFailoverTests : TimeoutFailoverTestBase
{
    private static void Fast(ZiarnoOptions o) => o.Failover.BreakAfterFailures = 100;   // the circuit breaker does not disturb the number of connections

    [Theory]
    [InlineData(false, 1, 2)]
    [InlineData(true, 1, 2)]
    [InlineData(false, 0, 1)]
    [InlineData(true, 0, 1)]
    [InlineData(false, 10, 3)]   // never above MaxRetries
    public async Task That_many_retries_before_the_fallback(bool streaming, int retries, int connections)
    {
        using var host = Build(more: o => { Fast(o); o.Retry.RetriesWithFallback = retries; });

        var (error, _) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("zrywa-z-zapasem"), streaming);

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);   // the answer of the fallback
        Assert.Equal(connections, _dropping.Connections);
        Assert.Equal(1, _rejecting.Connections);
    }

    [Fact]
    public async Task Without_a_fallback_the_full_number_of_retries()
    {
        using var host = Build(more: o => { Fast(o); o.Tasks["breaks-alone"] = new() { Model = "zrywajacy", Fallback = ["nieskonfigurowany"] }; });

        await FailsAsync(host.GetRequiredService<IZiarno>().Chat("breaks-alone"), streaming: false);

        Assert.Equal(3, _dropping.Connections);   // a fallback without a key does not count
    }

    [Fact]
    public async Task The_number_given_for_the_task_takes_precedence()
    {
        using var host = Build(more: o => { Fast(o); o.Tasks["patient"] = new() { Model = "zrywajacy", Fallback = ["zapas"], MaxRetries = 4 }; });

        await FailsAsync(host.GetRequiredService<IZiarno>().Chat("patient"), streaming: false);

        Assert.Equal(5, _dropping.Connections);
        Assert.Equal(1, _rejecting.Connections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fallback_skipped_after_an_outage_does_not_shorten_retries(bool streaming)
    {
        using var broken = new FaultyProvider(FaultyReply.ServerError());
        using var host = Build(more: o =>
        {
            o.Failover.BreakAfterFailures = 1;
            o.Providers["broken"] = new() { Type = "OpenAI", Endpoint = broken.Url, ApiKey = "nieistotny" };
            o.Models["broken"] = new() { Provider = "broken", Model = "gpt-6-luna", Reasoning = "low" };
            o.Tasks["breaks"] = new() { Model = "broken", MaxRetries = 0 };
            o.Tasks["with-broken"] = new() { Model = "zrywajacy", Fallback = ["broken"] };
        });
        var ai = host.GetRequiredService<IZiarno>();
        await FailsAsync(ai.Chat("breaks"), streaming: false);
        Assert.Equal(ModelState.Skipped, ai.ModelStatuses().Single(s => s.Model == "broken").State);

        await FailsAsync(ai.Chat("with-broken"), streaming);

        Assert.Equal(3, _dropping.Connections);   // handing over to a model that is down would only take the retries away
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unpaid_fallback_does_not_shorten_retries(bool streaming)
    {
        // With StopOnBillingFailure such a model ends the call, so handing over to it would turn a short disturbance into an error.
        using var unpaid = new FaultyProvider(FaultyReply.RateLimited(body: """{"error":{"message":"You exceeded your current quota","code":"insufficient_quota"}}"""));
        using var host = Build(more: o =>
        {
            o.Failover.BreakAfterFailures = 1;
            o.Providers["unpaid"] = new() { Type = "OpenAI", Endpoint = unpaid.Url, ApiKey = "nieistotny" };
            o.Models["unpaid"] = new() { Provider = "unpaid", Model = "gpt-6-luna", Reasoning = "low" };
            o.Tasks["breaks"] = new() { Model = "unpaid" };   // opens the circuit breaker, and the next task marks it with the billing refusal
            o.Tasks["checks"] = new() { Model = "unpaid", StopOnBillingFailure = true };
            o.Tasks["with-unpaid"] = new() { Model = "zrywajacy", Fallback = ["unpaid", "zapas"], StopOnBillingFailure = true };
        });
        var ai = host.GetRequiredService<IZiarno>();
        await FailsAsync(ai.Chat("breaks"), streaming: false);
        Assert.True((await FailsAsync(ai.Chat("checks"), streaming: false)).Error.IsProviderBillingFailure);

        await FailsAsync(ai.Chat("with-unpaid"), streaming);

        Assert.Equal(3, _dropping.Connections);
    }

    [Fact]
    public async Task A_task_with_its_own_number_of_retries_waits_for_the_ordinary_Retry_After()
    {
        using var limited = new FaultyProvider(FaultyReply.RateLimited(TimeSpan.FromSeconds(1)));
        using var host = Build(more: o =>
        {
            o.Retry.MaxRetryAfterSecondsWithFallback = 0;
            o.Providers["limit"] = new() { Type = "OpenAI", Endpoint = limited.Url, ApiKey = "nieistotny" };
            o.Models["limit"] = new() { Provider = "limit", Model = "gpt-6.1-sol", Reasoning = "low" };
            o.Tasks["patient"] = new() { Model = "limit", Fallback = ["zapas"], MaxRetries = 1 };
        });
        var ai = host.GetRequiredService<IZiarno>();

        await FailsAsync(ai.Chat("patient"), streaming: false);

        Assert.Equal(2, limited.Connections);
    }

    [Theory]
    [InlineData(LlmErrorKind.RateLimited)]
    [InlineData(LlmErrorKind.Timeout)]
    public void An_error_that_will_not_reach_the_fallback_keeps_the_full_retries(LlmErrorKind kind)
    {
        var error = new LlmException(kind, "gateway limit") { ChatRecovery = ChatRecoveryMode.SameRouteOnly };

        Assert.True(RetryPolicy.ShouldRetry(error, 2, new RetryOptions(), () => true, 0, out _, () => true));
        Assert.False(RetryPolicy.ShouldRetry(error, 3, new RetryOptions(), () => true, 0, out _, () => true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hedging_with_a_queued_fallback_also_switches_faster(bool streaming)
    {
        using var host = Build(more: o => { Fast(o); o.Tasks["race"] = new() { Model = "zrywajacy", Fallback = ["zapas"], HedgeAfterSeconds = 60 }; });

        var (error, _) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("race"), streaming);

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(2, _dropping.Connections);
    }

    [Fact]
    public async Task A_long_Retry_After_switches_at_once()
    {
        using var limited = new FaultyProvider(FaultyReply.RateLimited(TimeSpan.FromSeconds(40)));
        using var host = Build(more: o =>
        {
            o.Providers["limit"] = new() { Type = "OpenAI", Endpoint = limited.Url, ApiKey = "nieistotny" };
            o.Models["limit"] = new() { Provider = "limit", Model = "gpt-6.1-sol", Reasoning = "low" };
            o.Tasks["limit"] = new() { Model = "limit", Fallback = ["zapas"] };
        });

        var (error, elapsed) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("limit"), streaming: false);

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(1, limited.Connections);
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"elapsed {elapsed}");
    }

    [Theory]
    [InlineData(null, 0, true, true)]
    [InlineData(null, 1, true, false)]
    [InlineData(null, 1, false, true)]
    [InlineData(5, 0, true, true)]
    [InlineData(6, 0, true, false)]
    [InlineData(6, 0, false, true)]
    [InlineData(61, 0, false, false)]
    public void The_decision_depends_on_a_healthy_fallback(int? retryAfter, int attempt, bool ready, bool retried)
    {
        var error = new LlmException(LlmErrorKind.RateLimited, "429", retryAfter: retryAfter is { } s ? TimeSpan.FromSeconds(s) : null);

        Assert.Equal(retried, RetryPolicy.ShouldRetry(error, attempt, new RetryOptions(), () => true, 0, out _, () => ready));
    }

    [Fact]
    public void Speech_images_and_video_keep_the_full_retries()
    {
        // Another model means another voice or style there, so the call says nothing about a healthy fallback.
        var error = new LlmException(LlmErrorKind.ServerError, "503");

        Assert.True(RetryPolicy.ShouldRetry(error, 2, new RetryOptions(), FailoverAlternatives.Yes, 0, out _));
        Assert.False(RetryPolicy.ShouldRetry(error, 3, new RetryOptions(), FailoverAlternatives.Yes, 0, out _));
    }

    [Fact]
    public void Timeouts_do_not_use_up_the_retries_of_other_errors()
    {
        var error = new LlmException(LlmErrorKind.ServerError, "503");

        Assert.True(RetryPolicy.ShouldRetry(error, 1, new RetryOptions(), () => true, timeoutsBefore: 1, out _, () => true));
        Assert.False(RetryPolicy.ShouldRetry(error, 2, new RetryOptions(), () => true, timeoutsBefore: 1, out _, () => true));
    }

    [Fact]
    public void Only_healthy_models_in_the_queue_count_in_a_race()
    {
        var race = new RaceAlternatives(queued: 3, ready: 2);   // two healthy ones and a skipped one at the end
        race.Dequeued();
        Assert.True(race.Next.Ready());
        race.Dequeued();
        Assert.Equal((true, false), (race.Next.Any(), race.Next.Ready()));
        race.Dequeued();
        Assert.Equal((false, false), (race.Next.Any(), race.Next.Ready()));
    }
}

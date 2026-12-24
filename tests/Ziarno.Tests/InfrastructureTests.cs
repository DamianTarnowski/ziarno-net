using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>Retries, Retry-After headers, HTTP errors, stream reading, and usage scopes.</summary>
public sealed class InfrastructureTests
{
    [Fact]
    public void Retry_After_from_the_provider_takes_precedence_and_one_that_is_too_long_hands_control_to_failover()
    {
        var options = new RetryOptions { MaxRetries = 3, MaxRetryAfterSeconds = 60 };
        var shortWait = new LlmException(LlmErrorKind.RateLimited, "429", retryAfter: TimeSpan.FromSeconds(2));
        var longWait = new LlmException(LlmErrorKind.RateLimited, "429", retryAfter: TimeSpan.FromMinutes(5));

        Assert.True(RetryPolicy.ShouldRetry(shortWait, 0, options, out var delay));
        Assert.Equal(TimeSpan.FromSeconds(2), delay);
        Assert.False(RetryPolicy.ShouldRetry(longWait, 0, options, out _));
        Assert.False(RetryPolicy.ShouldRetry(shortWait, 3, options, out _));
        Assert.False(RetryPolicy.ShouldRetry(new LlmException(LlmErrorKind.InvalidRequest, "400"), 0, options, out _));

        // Negative time from the provider (a date from a skewed clock): retry right away, without an exception from Task.Delay.
        Assert.True(RetryPolicy.ShouldRetry(new LlmException(LlmErrorKind.RateLimited, "429", retryAfter: TimeSpan.FromSeconds(-2)), 0, options, out var negative));
        Assert.Equal(TimeSpan.Zero, negative);
    }

    /// <summary>A pause longer than a .NET timer accepts would end in ArgumentOutOfRangeException instead of the provider's error.</summary>
    [Fact]
    public void Retry_After_beyond_the_timer_range_is_not_waited_for()
    {
        var options = new RetryOptions { MaxRetries = 1, MaxRetryAfterSeconds = int.MaxValue };

        Assert.False(RetryPolicy.ShouldRetry(new LlmException(LlmErrorKind.RateLimited, "429", retryAfter: TimeSpan.FromSeconds(5_000_000)), 0, options, out _));
        Assert.True(RetryPolicy.ShouldRetry(new LlmException(LlmErrorKind.RateLimited, "429", retryAfter: TimeSpan.FromSeconds(TimerLimits.MaxSeconds)), 0, options, out var delay));
        Assert.InRange(delay, TimeSpan.Zero, TimerLimits.Max);
    }

    [Theory]
    [InlineData("Retry:MaxRetryAfterSeconds")]
    [InlineData("Failover:HedgeAfterSeconds")]
    [InlineData("Tasks:default: HedgeAfterSeconds")]
    [InlineData("Tasks:default: TimeoutSeconds")]
    [InlineData("Tasks:default: HeadersTimeoutSeconds")]
    [InlineData("Tasks:default: RoundTimeoutSeconds")]
    [InlineData("Tasks:default: CheckTimeoutSeconds")]
    public void Delays_beyond_the_timer_range_stop_the_startup(string setting)
    {
        IReadOnlyList<string> Errors(int seconds)
        {
            var options = CatalogTests.Config();
            var task = options.Tasks["default"];
            switch (setting)
            {
                case "Retry:MaxRetryAfterSeconds": options.Retry.MaxRetryAfterSeconds = seconds; break;
                case "Failover:HedgeAfterSeconds": options.Failover.HedgeAfterSeconds = seconds; break;
                case "Tasks:default: HedgeAfterSeconds": task.HedgeAfterSeconds = seconds; break;
                case "Tasks:default: TimeoutSeconds": task.TimeoutSeconds = seconds; break;
                case "Tasks:default: HeadersTimeoutSeconds": task.HeadersTimeoutSeconds = seconds; break;
                case "Tasks:default: RoundTimeoutSeconds": task.RoundTimeoutSeconds = seconds; break;
                default: task.CheckTimeoutSeconds = seconds; break;
            }

            return ZiarnoCatalog.Validate(options, ["AzureOpenAI", "Ollama"]);
        }

        Assert.Empty(Errors(TimerLimits.MaxSeconds));
        Assert.Contains($"{setting} must be at most {TimerLimits.MaxSeconds}", Assert.Single(Errors(TimerLimits.MaxSeconds + 1)), StringComparison.Ordinal);
    }

    [Fact]
    public void Backoff_grows_and_has_an_upper_limit()
    {
        var options = new RetryOptions { BaseDelayMs = 1000, MaxDelayMs = 5000, MaxRetries = 10 };
        var error = new LlmException(LlmErrorKind.ServerError, "500");

        RetryPolicy.ShouldRetry(error, 0, options, out var first);
        RetryPolicy.ShouldRetry(error, 8, options, out var late);

        Assert.InRange(first.TotalMilliseconds, 1000, 1300);
        Assert.Equal(5000, late.TotalMilliseconds);
    }

    [Fact]
    public void Headers_retry_after_ms_and_Retry_After()
    {
        using var ms = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        ms.Headers.TryAddWithoutValidation("retry-after-ms", "1500");
        using var seconds = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        seconds.Headers.TryAddWithoutValidation("Retry-After", "7");

        Assert.Equal(TimeSpan.FromMilliseconds(1500), ProviderHttp.RetryAfter(ms.Headers));
        Assert.Equal(TimeSpan.FromSeconds(7), ProviderHttp.RetryAfter(seconds.Headers));
    }

    [Theory]
    [InlineData(429, """{"error":{"code":"rate_limit_exceeded","message":"Za dużo"}}""", LlmErrorKind.RateLimited)]
    [InlineData(429, """{"error":{"code":"insufficient_quota","message":"Brak środków"}}""", LlmErrorKind.QuotaExhausted)]
    [InlineData(400, """{"error":{"code":"content_filter","message":"Zablokowane"}}""", LlmErrorKind.ContentFiltered)]
    [InlineData(400, """{"error":{"code":"context_length_exceeded","message":"Za długie"}}""", LlmErrorKind.ContextTooLong)]
    [InlineData(400, """{"error":{"code":"unsupported_value","message":"none"}}""", LlmErrorKind.InvalidRequest)]
    [InlineData(401, """{"error":{"code":"401","message":"Zły klucz"}}""", LlmErrorKind.Unauthorized)]
    [InlineData(503, "Service Unavailable", LlmErrorKind.Unavailable)]
    public void OpenAI_HTTP_errors(int status, string body, LlmErrorKind expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);

        var error = OpenAIErrors.FromHttp(status, response.Headers, body, "azure", "gpt-6.1-sol-eu");

        Assert.Equal(expected, error.Kind);
        Assert.Equal("azure", error.Provider);
        Assert.Equal(status, error.StatusCode);
    }

    [Fact]
    public async Task SSE_reading_joins_multiple_data_lines_and_skips_comments()
    {
        const string sse = "event: x\ndata: {\"a\":1}\n\n: komentarz\n\ndata: pierwsza\ndata: druga\n\ndata: [DONE]\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var events = new List<string>();

        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "test", null, TestContext.Current.CancellationToken))
        {
            events.Add(data);
        }

        Assert.Equal(["{\"a\":1}", "pierwsza\ndruga", "[DONE]"], events);
    }

    [Theory]
    [InlineData("""{"error":{"code":429,"message":"Limit"}}""", true)]
    [InlineData("""{"type":"error","error":{"type":"overloaded_error"}}""", true)]
    [InlineData("""{"choices":[{"message":{"content":"All of it"}}],"error":null}""", false)]
    [InlineData("""{"choices":[{"message":{"content":"The word \"error\""}}]}""", false)]
    [InlineData("""{"error":{"code":429,"message":"cut""", false)]
    public async Task Plain_JSON_in_a_stream_counts_only_when_it_reports_an_error(string json, bool read)
    {
        foreach (var body in new[] { json, json + "\n\ndata: [DONE]\n\n", json.Replace(",\"", ",\n  \"", StringComparison.Ordinal) })
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
            var events = new List<string>();
            await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "test", null, TestContext.Current.CancellationToken))
            {
                events.Add(data);
            }

            Assert.Equal(read ? 1 : 0, events.Count(e => e.StartsWith('{')));
            Assert.Equal(body.Contains("[DONE]", StringComparison.Ordinal), events.LastOrDefault() == "[DONE]");
        }
    }

    [Fact]
    public void Usage_scopes_sum_upward_and_close_in_order()
    {
        using var outer = UsageScope.Begin();
        UsageScope.Report(Record(0.10m));
        using (var inner = UsageScope.Begin())
        {
            UsageScope.Report(Record(0.05m));
            Assert.Equal(0.05m, inner.TotalCost);
            Assert.Same(inner, UsageScope.Current);
        }

        Assert.Same(outer, UsageScope.Current);
        Assert.Equal(0.15m, outer.TotalCost);
        Assert.Equal(2, outer.Calls);
    }

    private static LlmUsageRecord Record(decimal cost) => new()
    {
        Task = "t", Model = "m", Provider = "p", Cost = cost, Currency = "USD", InputTokens = 10, OutputTokens = 5,
    };
}

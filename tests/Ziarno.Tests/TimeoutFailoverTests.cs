using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A timeout when there is a fallback model: no retries on the same model, immediate failover; without a fallback, normal
/// retries. No models are involved: the provider "stays silent" on a local socket (accepts the connection, reads the request, does not
/// reply, counts connections and stores request bodies), the "fallback" on a local server replies 400 at once (an error without failover
/// and without retries, so the end of the call is visible immediately), and a third server breaks every connection (a connection error,
/// still retried).
/// </summary>
public abstract class TimeoutFailoverTestBase : IDisposable
{
    // Faulty providers from the shared FaultyProvider test helper.
    private protected readonly FaultyProvider _silent = new(FaultyReply.Silent());
    private protected readonly FaultyProvider _rejecting = new(FaultyReply.BadRequest());
    private protected readonly FaultyProvider _dropping = new(FaultyReply.Drop());
    private protected readonly FaultyProvider _rateLimitedOnce = new(FaultyReply.RateLimited(), FaultyReply.Silent());

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Configure(ZiarnoOptions o, int? timeoutRetries = null)
    {
        o.FailOnMissingCredentials = false;
        o.Retry.MaxRetries = 2;
        o.Retry.BaseDelayMs = 1;
        o.Retry.MaxDelayMs = 5;
        if (timeoutRetries is { } retries)
        {
            o.Retry.TimeoutRetriesWithFallback = retries;
        }

        // TimeoutSeconds applies without streaming (waiting for the whole response), HeadersTimeoutSeconds to the stream headers.
        o.Providers["cichy"] = new()
        {
            Type = "OpenAI", Endpoint = _silent.Url, ApiKey = "nieistotny", TimeoutSeconds = 1, Settings = { ["HeadersTimeoutSeconds"] = "1" },
        };
        o.Providers["odrzuca"] = new() { Type = "OpenAI", Endpoint = _rejecting.Url, ApiKey = "nieistotny" };
        o.Providers["zrywa"] = new() { Type = "OpenAI", Endpoint = _dropping.Url, ApiKey = "nieistotny" };
        o.Providers["bez-klucza"] = new() { Type = "OpenAI", Endpoint = _rejecting.Url };
        o.Providers["raz-429"] = new()
        {
            Type = "OpenAI", Endpoint = _rateLimitedOnce.Url, ApiKey = "nieistotny", TimeoutSeconds = 1, Settings = { ["HeadersTimeoutSeconds"] = "1" },
        };
        o.Models["cichy"] = new() { Provider = "cichy", Model = "gpt-6.1-sol", Reasoning = "low" };
        o.Models["zapas"] = new() { Provider = "odrzuca", Model = "gpt-6-luna", Reasoning = "low" };
        o.Models["zrywajacy"] = new() { Provider = "zrywa", Model = "gpt-6.1-sol", Reasoning = "low" };
        o.Models["nieskonfigurowany"] = new() { Provider = "bez-klucza", Model = "gpt-6-luna", Reasoning = "low" };
        o.Models["przeciazony"] = new() { Provider = "raz-429", Model = "gpt-6.1-sol", Reasoning = "low" };
        o.Tasks["default"] = new() { Model = "cichy", Fallback = ["zapas"] };
        o.Tasks["sam"] = new() { Model = "cichy" };
        o.Tasks["zapas-bez-klucza"] = new() { Model = "cichy", Fallback = ["nieskonfigurowany"] };
        o.Tasks["zrywa-z-zapasem"] = new() { Model = "zrywajacy", Fallback = ["zapas"] };
        o.Tasks["429-potem-cisza"] = new() { Model = "przeciazony", Fallback = ["zapas"] };
        o.Tasks["hedging-po-limicie"] = new() { Model = "cichy", Fallback = ["zapas"], HedgeAfterSeconds = 5 };
        o.Tasks["hedging-szybki"] = new() { Model = "cichy", Fallback = ["zapas"], HedgeAfterSeconds = 0.2 };
    }

    private protected ServiceProvider Build(int? timeoutRetries = null, Action<ZiarnoOptions>? more = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o, timeoutRetries);
            more?.Invoke(o);
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private protected static async Task<(LlmException Error, TimeSpan Elapsed)> FailsAsync(IChatClient chat, bool streaming)
    {
        var watch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (streaming)
            {
                await foreach (var _ in chat.GetStreamingResponseAsync("Odpowiedz jednym słowem.", cancellationToken: Ct))
                {
                }
            }
            else
            {
                await chat.GetResponseAsync("Odpowiedz jednym słowem.", cancellationToken: Ct);
            }
        });
        return (error, watch.Elapsed);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _silent.Dispose();
        _rejecting.Dispose();
        _dropping.Dispose();
        _rateLimitedOnce.Dispose();
    }
}

/// <summary>One model, a fallback, the number of retries, connection errors, without and with streaming.</summary>
public sealed class TimeoutFailoverTests : TimeoutFailoverTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Single_model_retries_normally_after_a_timeout(bool streaming)
    {
        // A 2 s margin and WaitForRequestsAsync remove the race between a 1-second timeout and TCP connect under CPU load.
        using var host = Build(more: o =>
        {
            o.Providers["cichy"].TimeoutSeconds = 2;
            o.Providers["cichy"].Settings["HeadersTimeoutSeconds"] = "2";
        });

        var (error, elapsed) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("sam"), streaming);

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        await _silent.WaitForRequestsAsync(3, cancellationToken: Ct);
        Assert.Equal(3, _silent.Connections);   // 1 + MaxRetries
        Assert.True(elapsed >= TimeSpan.FromSeconds(5.5), $"elapsed {elapsed}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_a_fallback_a_timeout_fails_over_immediately(bool streaming)
    {
        using var host = Build();

        var (error, elapsed) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat(), streaming);

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);   // the fallback's response, not the timeout of the primary model
        await _silent.WaitForRequestsAsync(1, cancellationToken: Ct);
        Assert.Equal(1, _silent.Connections);
        Assert.Equal(1, _rejecting.Connections);
        Assert.True(elapsed < TimeSpan.FromSeconds(15), $"elapsed {elapsed}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutRetriesWithFallback_retries_that_many_times_before_the_fallback(bool streaming)
    {
        using var host = Build(timeoutRetries: 1, more: o =>
        {
            o.Providers["cichy"].TimeoutSeconds = 2;
            o.Providers["cichy"].Settings["HeadersTimeoutSeconds"] = "2";
        });

        var (error, _) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat(), streaming);

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        await _silent.WaitForRequestsAsync(2, cancellationToken: Ct);
        Assert.Equal(2, _silent.Connections);
        Assert.Equal(1, _rejecting.Connections);
    }

    [Fact]
    public async Task Timeout_retries_are_counted_separately_from_429()
    {
        using var host = Build(timeoutRetries: 1);

        var (error, _) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("429-potem-cisza"), streaming: false);

        // 429 (retried) → timeout (the first one, retried: TimeoutRetriesWithFallback 1) → timeout → fallback.
        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(3, _rateLimitedOnce.Connections);
        Assert.Equal(1, _rejecting.Connections);
    }

    [Fact]
    public async Task Connection_errors_are_still_retried_despite_a_fallback()
    {
        using var host = Build();

        var (error, _) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("zrywa-z-zapasem"), streaming: false);

        Assert.Equal(LlmErrorKind.InvalidRequest, error.Kind);
        Assert.Equal(2, _dropping.Connections);   // Unavailable: 1 + RetriesWithFallback, then the fallback
        Assert.Equal(1, _rejecting.Connections);
    }
}

/// <summary>Upper limit, a fallback without credentials, the body of provider requests, options binding, validation.</summary>
public sealed class TimeoutFailoverOptionsTests : TimeoutFailoverTestBase
{
    [Fact]
    public async Task TimeoutRetriesWithFallback_above_MaxRetries_stops_at_MaxRetries()
    {
        using var host = Build(timeoutRetries: 10, more: o =>
        {
            o.Providers["cichy"].TimeoutSeconds = 2;
            o.Providers["cichy"].Settings["HeadersTimeoutSeconds"] = "2";
        });

        await FailsAsync(host.GetRequiredService<IZiarno>().Chat(), streaming: false);

        await _silent.WaitForRequestsAsync(3, cancellationToken: Ct);
        Assert.Equal(3, _silent.Connections);
    }

    [Fact]
    public async Task Fallback_without_credentials_does_not_count()
    {
        using var host = Build(more: o =>
        {
            o.Providers["cichy"].TimeoutSeconds = 2;
            o.Providers["cichy"].Settings["HeadersTimeoutSeconds"] = "2";
        });

        var (error, _) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("zapas-bez-klucza"), streaming: false);

        // A model without a key is not in the failover order; the primary model is the only one, so it retries normally.
        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        await _silent.WaitForRequestsAsync(3, cancellationToken: Ct);
        Assert.Equal(3, _silent.Connections);
        Assert.Equal(0, _rejecting.Connections);
    }

    [Fact]
    public async Task Fallback_information_does_not_reach_the_provider_request()
    {
        // This test checks request bodies, not timing; a 2 s margin and WaitForRequestsAsync remove the race under CPU load.
        using var host = Build(more: o => o.Providers["cichy"].TimeoutSeconds = 2);
        var ai = host.GetRequiredService<IZiarno>();

        await FailsAsync(ai.Chat("sam"), streaming: false);   // without a fallback: 3 requests
        await FailsAsync(ai.Chat(), streaming: false);        // with a fallback: 1 request

        await _silent.WaitForRequestsAsync(4, cancellationToken: Ct);
        var bodies = _silent.Bodies;
        Assert.Equal(4, bodies.Count);
        Assert.All(bodies, body => Assert.Equal(bodies[0], body));
        Assert.Contains("\"gpt-6.1-sol\"", bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("ziarno", bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("failover", bodies[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Option_from_configuration_and_default_of_zero()
    {
        static RetryOptions Bind(Dictionary<string, string?> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            using var services = new ServiceCollection().AddZiarno(configuration).Services.BuildServiceProvider();
            return services.GetRequiredService<IOptions<ZiarnoOptions>>().Value.Retry;
        }

        Assert.Equal(0, Bind([]).TimeoutRetriesWithFallback);
        var retry = Bind(new() { ["Ziarno:Retry:TimeoutRetriesWithFallback"] = "3", ["Ziarno:Retry:MaxRetries"] = "5" });
        Assert.Equal((3, 5), (retry.TimeoutRetriesWithFallback, retry.MaxRetries));
    }

    [Fact]
    public void Negative_value_stops_startup()
    {
        using var host = Build(timeoutRetries: -1);

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IZiarno>());
        Assert.Contains(error.Failures, f => f.StartsWith("Retry:TimeoutRetriesWithFallback must not be negative", StringComparison.Ordinal));
    }
}

/// <summary>The task timeout replaces the provider timeout, without streaming and in a stream, in both directions.</summary>
public sealed class TaskTimeoutTests : TimeoutFailoverTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task_timeout_longer_than_the_provider_timeout_extends_the_wait(bool streaming)
    {
        using var host = Build(more: o =>
        {
            o.Retry.MaxRetries = 0;
            o.Tasks["dlugie"] = new() { Model = "cichy", TimeoutSeconds = 3, HeadersTimeoutSeconds = 3 };
        });

        var (error, elapsed) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("dlugie"), streaming);

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.Equal(1, _silent.Connections);
        Assert.True(elapsed >= TimeSpan.FromSeconds(2.8), $"elapsed {elapsed}; the provider has 1 s, the task 3 s");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task_timeout_shorter_than_the_provider_timeout_shortens_the_wait(bool streaming)
    {
        using var host = Build(more: o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["cichy-dlugo"] = new()
            {
                Type = "OpenAI", Endpoint = _silent.Url, ApiKey = "nieistotny", TimeoutSeconds = 60, Settings = { ["HeadersTimeoutSeconds"] = "60" },
            };
            o.Models["cichy-dlugo"] = new() { Provider = "cichy-dlugo", Model = "gpt-6.1-sol", Reasoning = "low" };
            o.Tasks["krotkie"] = new() { Model = "cichy-dlugo", TimeoutSeconds = 1, HeadersTimeoutSeconds = 1 };
        });

        var (error, elapsed) = await FailsAsync(host.GetRequiredService<IZiarno>().Chat("krotkie"), streaming);

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.True(elapsed < TimeSpan.FromSeconds(15), $"elapsed {elapsed}; the provider has 60 s, the task 1 s");
    }

    [Fact]
    public async Task Task_without_its_own_timeout_keeps_the_provider_timeout()
    {
        using var host = Build(more: o =>
        {
            o.Retry.MaxRetries = 0;
            o.Tasks["dlugie"] = new() { Model = "cichy", TimeoutSeconds = 60 };
        });
        var ai = host.GetRequiredService<IZiarno>();
        _ = ai.Chat("dlugie");   // a pipeline with a longer timeout built earlier does not change the client of other tasks

        var (error, elapsed) = await FailsAsync(ai.Chat("sam"), streaming: false);

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.True(elapsed < TimeSpan.FromSeconds(15), $"elapsed {elapsed}");
    }

    [Fact]
    public void Task_timeout_must_be_positive()
    {
        using var host = Build(more: o => o.Tasks["zle"] = new() { Model = "cichy", TimeoutSeconds = 0, HeadersTimeoutSeconds = -1 });

        var error = Assert.ThrowsAny<Exception>(() => host.GetRequiredService<IZiarno>());

        Assert.Contains("Tasks:zle: TimeoutSeconds must be positive", error.Message, StringComparison.Ordinal);
        Assert.Contains("Tasks:zle: HeadersTimeoutSeconds must be positive", error.Message, StringComparison.Ordinal);
    }
}

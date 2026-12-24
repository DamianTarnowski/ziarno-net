using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// The <c>CheckAsync</c> timeout per task: an explicit <c>Tasks:{t}:CheckTimeoutSeconds</c> wins over the timeout from the call;
/// without both it is 60 s, or the task's own timeout + 15 s when that is longer. Runs on a local socket with a silent provider and
/// a provider that returns a recorded response after 2 s.
/// </summary>
public sealed class CheckTimeoutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TaskRoute Route(int? timeout = null, int? round = null, int? check = null) =>
        new("t", [new ModelRoute("m", "p", "OpenAI", "gpt-6-luna", null, null, null, null, null, false, null)], false, 10)
        {
            TimeoutSeconds = timeout,
            RoundTimeoutSeconds = round,
            CheckTimeoutSeconds = check,
        };

    [Fact]
    public void Timeout_computed_from_the_task_explicit_and_from_the_call()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), ZiarnoChecks.TaskCheckTimeout(Route()));
        Assert.Equal(TimeSpan.FromSeconds(60), ZiarnoChecks.TaskCheckTimeout(Route(timeout: 30)));        // a shorter own timeout changes nothing
        Assert.Equal(TimerLimits.Max, ZiarnoChecks.TaskCheckTimeout(Route(timeout: TimerLimits.MaxSeconds)));   // the margin does not exceed what a timer accepts
        Assert.Equal(TimeSpan.FromSeconds(195), ZiarnoChecks.TaskCheckTimeout(Route(timeout: 180)));      // reading a document, 180 s
        Assert.Equal(TimeSpan.FromSeconds(105), ZiarnoChecks.TaskCheckTimeout(Route(timeout: 50, round: 90)));
        Assert.Equal(TimeSpan.FromSeconds(10), ZiarnoChecks.TaskCheckTimeout(Route(timeout: 180), TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(240), ZiarnoChecks.TaskCheckTimeout(Route(timeout: 180, check: 240), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Explicit_task_timeout_wins_over_the_call_timeout()
    {
        await using var slow = new FaultyProvider(
            FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-cache-write.json")).After(TimeSpan.FromSeconds(2)));
        await using var silent = new FaultyProvider(FaultyReply.Silent());
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["wolny"] = new() { Type = "OpenAI", Endpoint = slow.Url, ApiKey = "nieistotny", TimeoutSeconds = 30 };
            o.Providers["cichy"] = new() { Type = "OpenAI", Endpoint = silent.Url, ApiKey = "nieistotny", TimeoutSeconds = 30 };
            o.Models["wolny"] = new() { Provider = "wolny", Model = "gpt-6.1-sol-eu" };
            o.Models["cichy"] = new() { Provider = "cichy", Model = "gpt-6.1-sol-eu" };
            o.Tasks["odczyt"] = new() { Model = "wolny", CheckTimeoutSeconds = 5 };    // a slow task with its own check timeout
            o.Tasks["czat"] = new() { Model = "wolny" };                               // the same model, timeout from the call
            o.Tasks["cisza"] = new() { Model = "cichy", CheckTimeoutSeconds = 1 };
        }).AddOpenAI();
        await using var provider = services.BuildServiceProvider();

        var watch = Stopwatch.StartNew();
        var checks = await provider.GetRequiredService<IZiarno>().CheckAsync(timeout: TimeSpan.FromSeconds(1), cancellationToken: Ct);
        var byName = checks.ToDictionary(c => c.Name);

        Assert.True(byName["odczyt"].Ok, byName["odczyt"].Error);
        Assert.True(byName["odczyt"].Duration >= TimeSpan.FromSeconds(1.9));
        Assert.False(byName["czat"].Ok);
        Assert.Equal("no response within 1 s", byName["czat"].Error);
        Assert.False(byName["cisza"].Ok);
        Assert.InRange(byName["cisza"].Duration, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(4));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
    }

    /// <summary>The longest allowed connection limit plus the margin, or times the number of models, still fits a timer.</summary>
    [Theory]
    [InlineData(4_294_967, 1)]
    [InlineData(3_000_000, 2)]
    public void Derived_limit_of_a_speech_image_or_voice_check_fits_a_timer(int seconds, int models)
    {
        var limit = ZiarnoChecks.SpeechCheckTimeout(null, seconds, models);

        using var source = new CancellationTokenSource();
        source.CancelAfter(limit);
        Assert.True(limit >= TimeSpan.FromSeconds(4_294_900));
    }

    [Fact]
    public void Non_positive_check_timeout_stops_startup()
    {
        var options = new ZiarnoOptions();
        options.Providers["p"] = new() { Type = "OpenAI", ApiKey = "x" };
        options.Models["m"] = new() { Provider = "p", Model = "gpt-6-luna" };
        options.Tasks["default"] = new() { Model = "m", CheckTimeoutSeconds = 0 };
        Assert.Contains(ZiarnoCatalog.Validate(options, ["OpenAI"]), e => e.Contains("CheckTimeoutSeconds", StringComparison.Ordinal));
    }
}

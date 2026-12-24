using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Timeout of a single call from <see cref="ZiarnoKeys.TimeoutSeconds"/> and <see cref="IZiarno.TryRoute"/>. A local faulty
/// provider (<see cref="FaultyProvider"/>) stays silent or answers with a recorded Responses API response after a delay. Delays are at
/// least twice as long as the timeout they must exceed, and timeouts that must suffice are over ten times longer than the delay, so
/// the result does not depend on the speed of the machine.
/// </summary>
public sealed class CallTimeoutKeyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ServiceProvider Build(FaultyProvider server, int? taskTimeoutSeconds)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["openai"] = new()
            {
                Type = "OpenAI", Endpoint = server.Url, ApiKey = "k", TimeoutSeconds = 60,
                Settings = { ["HeadersTimeoutSeconds"] = "60", ["StreamIdleTimeoutSeconds"] = "60" },
            };
            o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna", Reasoning = "low" };
            o.Tasks["faktury"] = new() { Model = "luna", TimeoutSeconds = taskTimeoutSeconds };
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static FaultyReply Text(TimeSpan? delay = null)
    {
        var reply = FaultyReply.Body(Fixture("responses-cache-write.json"));
        return delay is { } wait ? reply.After(wait) : reply;
    }

    private static ChatOptions WithTimeout(object seconds) => new() { AdditionalProperties = new() { [ZiarnoKeys.TimeoutSeconds] = seconds } };

    [Fact]
    public async Task Key_shortens_the_task_timeout_and_ends_with_a_Timeout_error()
    {
        await using var server = new FaultyProvider(FaultyReply.Silent());
        using var host = Build(server, taskTimeoutSeconds: 60);
        var watch = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat("faktury").GetResponseAsync("Hej", WithTimeout(1), Ct));

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.Contains(ZiarnoKeys.TimeoutSeconds, error.Message, StringComparison.Ordinal);
        Assert.Equal(("luna", "openai", "gpt-6-luna"), (error.ModelAlias, error.Provider, error.ProviderModel));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"timeout from the key (1 s), not from the task (60 s): {watch.Elapsed}");
    }

    [Fact]
    public async Task Key_extends_the_task_timeout()
    {
        await using var server = new FaultyProvider(Text(TimeSpan.FromSeconds(2)));

        // Without the key, the task timeout (1 s) is too short for a response after 2 s.
        using (var plain = Build(server, taskTimeoutSeconds: 1))
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => plain.GetRequiredService<IZiarno>().Chat("faktury").GetResponseAsync("Hej", cancellationToken: Ct));
            Assert.Equal(LlmErrorKind.Timeout, error.Kind);
            Assert.DoesNotContain(ZiarnoKeys.TimeoutSeconds, error.Message, StringComparison.Ordinal);
        }

        // With a 30 s key the same provider and task answer (a separate container: no circuit breaker state from the first error).
        using var host = Build(server, taskTimeoutSeconds: 1);
        var response = await host.GetRequiredService<IZiarno>().Chat("faktury").GetResponseAsync("Hej", WithTimeout(30), Ct);
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    [Fact]
    public async Task Key_is_not_sent_to_the_provider_and_the_caller_options_are_kept()
    {
        await using var server = new FaultyProvider(Text());
        using var host = Build(server, taskTimeoutSeconds: null);
        var options = WithTimeout(30.5);

        await host.GetRequiredService<IZiarno>().Chat("faktury").GetResponseAsync("Hej", options, Ct);

        Assert.DoesNotContain("timeout", Assert.Single(server.Bodies), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(30.5, options.AdditionalProperties![ZiarnoKeys.TimeoutSeconds]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData("30")]
    public async Task Value_other_than_a_positive_number_is_ignored(object value)
    {
        await using var server = new FaultyProvider(Text(TimeSpan.FromSeconds(2)));
        using var host = Build(server, taskTimeoutSeconds: 1);

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Chat("faktury").GetResponseAsync("Hej", WithTimeout(value), Ct));

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);   // the task timeout, not the key timeout
        Assert.DoesNotContain(ZiarnoKeys.TimeoutSeconds, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("timeout", Assert.Single(server.Bodies), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task In_a_stream_the_key_does_not_limit_the_time()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Fixture("responses-text-stream.sse"), "text/event-stream").After(TimeSpan.FromSeconds(1.5)));
        using var host = Build(server, taskTimeoutSeconds: null);

        var response = await host.GetRequiredService<IZiarno>().Chat("faktury")
            .GetStreamingResponseAsync("Hej", WithTimeout(0.5), Ct).ToChatResponseAsync(Ct);

        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.DoesNotContain("timeout", Assert.Single(server.Bodies), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryRoute_does_not_throw_for_an_unknown_task()
    {
        await using var server = new FaultyProvider(Text());
        using var host = Build(server, taskTimeoutSeconds: 7);
        var ai = host.GetRequiredService<IZiarno>();

        Assert.True(ai.TryRoute("faktury", out var route));
        Assert.Equal(("faktury", "luna", 7), (route.Task, route.Primary.ModelAlias, route.TimeoutSeconds));
        Assert.True(ai.TryRoute("FAKTURY", out var upper));   // case handling as in Route
        Assert.Same(route, upper);
        Assert.False(ai.TryRoute("brak", out var none));
        Assert.Null(none);
        Assert.Throws<InvalidOperationException>(() => ai.Route("brak"));
        Assert.Throws<ArgumentNullException>(() => ai.TryRoute(null!, out _));
    }
}

using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Canceling the losing hedging branch is not a warning: <c>OpenTelemetryChatClient</c> from MEAI logs every exception as Warning,
/// so Ziarno gives it a logger that writes <see cref="OperationCanceledException"/> at Debug. Provider errors
/// (<see cref="LlmException"/>, timeouts included) keep their level.
/// </summary>
public sealed class CancellationLoggingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FaultyReply Recording(string name) => FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Cancellation_drops_to_Debug_and_provider_errors_keep_their_level()
    {
        var provider = new ListLoggerProvider();
        var logger = new CancellationDemotingLogger(provider.CreateLogger("test"));

        logger.Log(LogLevel.Warning, default, "przegrany", new TaskCanceledException(), (s, _) => s);
        logger.Log(LogLevel.Error, default, "przerwane", new OperationCanceledException(), (s, _) => s);
        logger.Log(LogLevel.Warning, default, "dostawca", new LlmException(LlmErrorKind.Timeout, "no response", innerException: new TaskCanceledException()), (s, _) => s);
        logger.Log(LogLevel.Warning, default, "without exception", null, (s, _) => s);

        Assert.Equal(
            [(LogLevel.Debug, "przegrany"), (LogLevel.Debug, "przerwane"), (LogLevel.Warning, "dostawca"), (LogLevel.Warning, "without exception")],
            provider.Entries.Select(e => (e.Level, e.Message)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hedging_loser_does_not_log_a_warning_with_the_cancellation(bool streaming)
    {
        // The primary is silent; after 0.3 s the fallback starts and answers, and the primary branch is canceled (it lost the race).
        await using var primary = new FaultyProvider(FaultyReply.Silent());
        await using var fallback = new FaultyProvider(Recording(streaming ? "responses-text-stream.sse" : "responses-cache-write.json"));
        var logs = new ListLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["glowny"] = new()
            {
                Type = "OpenAI", Endpoint = primary.Url, ApiKey = "nieistotny", TimeoutSeconds = 30,
                Settings = { ["HeadersTimeoutSeconds"] = "30", ["StreamIdleTimeoutSeconds"] = "30" },
            };
            o.Providers["zapas"] = new() { Type = "OpenAI", Endpoint = fallback.Url, ApiKey = "nieistotny" };
            o.Models["glowny"] = new() { Provider = "glowny", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            o.Models["zapas"] = new() { Provider = "zapas", Model = "gpt-6-luna", Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "glowny", Fallback = ["zapas"], HedgeAfterSeconds = 0.3 };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        using var usage = UsageScope.Begin();
        var response = streaming
            ? await chat.GetStreamingResponseAsync("Napisz jedno zdanie.", cancellationToken: Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Napisz jedno zdanie.", cancellationToken: Ct);

        // The loser finishes after the response (cancellation and an abandoned record); wait at most 3 s for its record.
        for (var i = 0; i < 60 && !usage.Records.Any(r => r.Operation == "abandoned"); i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Equal("zapas", response.GetModelAlias());
        Assert.Contains(usage.Records, r => r.Operation == "abandoned" && r.Model == "glowny");
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Warning && e.Exception is OperationCanceledException);
    }

    private sealed record Entry(LogLevel Level, string Message, Exception? Exception);

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<Entry> _entries = new();

        public IReadOnlyList<Entry> Entries => [.. _entries];

        public ILogger CreateLogger(string categoryName) => new Logger(_entries);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<Entry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new Entry(logLevel, formatter(state, exception), exception));
        }
    }
}

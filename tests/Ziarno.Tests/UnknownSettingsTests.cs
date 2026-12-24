using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ziarno.Tests;

/// <summary>A misspelled setting leaves a trace in the startup log instead of silently turning off, for example, the fallback model.</summary>
public sealed class UnknownSettingsTests
{
    private static readonly Dictionary<string, string?> Valid = new()
    {
        ["Ziarno:Providers:p:Type"] = "OpenAI",
        ["Ziarno:Providers:p:ApiKey"] = "offline-fixture",
        ["Ziarno:Providers:p:Settings:Anything"] = "x",
        ["Ziarno:Models:main:provider"] = "p",
        ["Ziarno:Models:main:Model"] = "test",
        ["Ziarno:Models:spare:Provider"] = "p",
        ["Ziarno:Models:spare:Model"] = "test-2",
        ["Ziarno:Tasks:default:Model"] = "main",
        ["Ziarno:Tasks:default:_note"] = "a comment",
        ["Ziarno:OwnSettings:Something"] = "1",
    };

    [Theory]
    [InlineData(null, null)]
    [InlineData("Ziarno:Tasks:default:Fallback:0", null)]
    [InlineData("Ziarno:Tasks:default:Fallbacks:0", "Ziarno:Tasks:default: Ziarno has no setting 'Fallbacks' and ignores it. Did you mean 'Fallback'?")]
    [InlineData("Ziarno:Models:spare:PriceList", "Ziarno:Models:spare: Ziarno has no setting 'PriceList' and ignores it.")]
    public void Unknown_setting_goes_to_the_startup_log(string? key, string? expected)
    {
        var values = new Dictionary<string, string?>(Valid);
        if (key is not null)
        {
            values[key] = "spare";
        }

        using var log = new Warnings();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(log));
        services.AddZiarno(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).AddOpenAI();
        using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<IZiarno>();

        var found = log.Lines.Where(l => l.Contains("has no setting", StringComparison.Ordinal)).ToList();
        if (expected is null)
        {
            Assert.Empty(found);
        }
        else
        {
            Assert.EndsWith(expected, Assert.Single(found), StringComparison.Ordinal);
        }
    }

    private sealed class Warnings : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Lines.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
